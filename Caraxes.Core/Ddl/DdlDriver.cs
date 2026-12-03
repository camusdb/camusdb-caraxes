/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Caraxes.Core.Cluster;
using Caraxes.Core.Nemesis;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Ddl;

/// <summary>
/// Runs the <c>ddl:</c> block of a scenario beside its workload, from the host, against every node's REST port, and
/// records everything to one history on one clock (the nemesis timeline's: both start when the workload run starts).
/// <list type="bullet">
/// <item>Before the migrators start, it creates each template's starting objects with autocommit DDL.</item>
/// <item>Migrators run one template at a time in an explicit transaction on a random node, and end it with COMMIT,
/// ROLLBACK, or nothing (abandoned). A migration refused with a retryable code is run again from BEGIN as a new
/// migration.</item>
/// <item>Observers, bound to a node each, read the templates' slots with one statement per read.</item>
/// <item>Writers write rows that the staged constraints must refuse; the autocommit client creates and drops tables
/// and builds an index, the path that shares the DDL lock.</item>
/// <item>A setting flip pauses the migrators and turns <c>transactional_ddl_enabled</c> off and on around a transaction
/// that straddles the change. A branch is forked from the database at an interval and read whole.</item>
/// </list>
/// After the workload, <see cref="VerifyEndStateAsync"/> reads the quiescent cluster back.
/// </summary>
public sealed class DdlDriver : IDisposable
{
    private readonly DdlSpec spec;

    private readonly string database;

    private readonly IReadOnlyList<NodePlan> nodes;

    private readonly DdlClient client = new();

    private readonly Stopwatch clock = Stopwatch.StartNew();

    private readonly DateTime startUtc = DateTime.UtcNow;

    private readonly DdlRegistry registry = new();

    private readonly List<(DdlTemplate Template, int Weight)> templates;

    private readonly TimeSpan startAfter;

    private readonly TimeSpan runFor;

    private readonly TimeSpan statementTimeout;

    private readonly TimeSpan probeTimeout;

    private readonly ConcurrentBag<DdlTxnHandle> abandoned = [];

    private readonly ConcurrentDictionary<int, DdlFlipRecord> flipsDone = new();

    /// <summary>The migrations between BEGIN and their end, for a fault that looks for one in a given state.</summary>
    private readonly ConcurrentDictionary<long, DdlTxnRecord> open = new();

    private volatile bool paused;

    private int inFlight;

    private int seed = 7;

    private double migratorsStart;

    private double migratorsStop;

    public DdlDriver(DdlSpec spec, string workloadDatabase, string workloadWarmup, string workloadDuration, IReadOnlyList<NodePlan> nodes, string historyPath)
    {
        this.spec = spec;
        this.nodes = nodes;
        database = spec.EffectiveDatabase(workloadDatabase);
        startAfter = spec.EffectiveStartAfter(workloadWarmup);
        runFor = spec.EffectiveRunFor(workloadDuration);
        statementTimeout = TimeSpan.FromSeconds(spec.StatementTimeoutSeconds);
        probeTimeout = TimeSpan.FromSeconds(spec.ProbeTimeoutSeconds);
        templates = spec.Templates.Where(t => t.Value > 0).OrderBy(t => DdlSpec.TemplateNames.ToList().IndexOf(t.Key))
            .Select(t => (DdlTemplate.Create(t.Key), t.Value)).ToList();
        History = new DdlHistory(historyPath);
    }

    public DdlHistory History { get; }

    public DdlSpec Spec => spec;

    /// <summary>Milliseconds since the driver started: the clock of every record.</summary>
    public double Now() => clock.Elapsed.TotalMilliseconds;

    /// <summary>Why the driver did not run its migrators, or null.</summary>
    public string? SetupError { get; private set; }

    private Random NewRandom() => new(Interlocked.Increment(ref seed) * 7919);

    private void Note(string text)
    {
        History.Add(new DdlNoteRecord { Time = Now(), Text = text });
        Console.WriteLine($"    ddl: {text}");
    }

    private DdlHeaderRecord Header() => new()
    {
        StartUtc = startUtc,
        Database = database,
        Nodes = nodes.Select(n => n.Name).ToList(),
        Templates = spec.Templates.Where(t => t.Value > 0).ToDictionary(t => t.Key, t => t.Value),
        MigratorsStart = migratorsStart,
        MigratorsStop = migratorsStop,
    };

    /// <summary>
    /// Runs the driver. <paramref name="stopToken"/> stops it early (the workload ended); <paramref name="abortToken"/>
    /// cancels the statements in flight (the run was interrupted).
    /// </summary>
    public async Task RunAsync(CancellationToken stopToken, CancellationToken abortToken)
    {
        migratorsStart = startAfter.TotalMilliseconds;
        migratorsStop = (startAfter + runFor).TotalMilliseconds;
        History.Add(Header());

        try
        {
            await SetupAsync(abortToken).ConfigureAwait(false);
        }
        catch (DdlSetupException e)
        {
            SetupError = e.Message;
            Note($"setup failed: {e.Message}");
            History.Flush();
            return;
        }

        TimeSpan wait = startAfter - clock.Elapsed;
        if (wait > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(wait, stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Note("the workload ended before the migrators started");
                History.Flush();
                return;
            }
        }

        migratorsStart = Now();
        using CancellationTokenSource window = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        window.CancelAfter(runFor);
        using CancellationTokenSource readers = CancellationTokenSource.CreateLinkedTokenSource(abortToken);

        Note($"{spec.Migrators} migrator(s), {spec.ObserversPerNode * nodes.Count} observer(s), {(spec.Uses("shared_constraint") ? spec.Writers : 0)} writer(s), " +
             $"{spec.Autocommit} autocommit client(s) for {runFor.TotalSeconds:0} s");

        // The migrators' window ends when they and the flips are done; the autocommit client and the branches stop at
        // the same moment but may still be finishing a statement, which must not stretch the window.
        List<Task> work = [];
        for (int i = 0; i < spec.Migrators; i++)
            work.Add(MigratorAsync($"m{i + 1}", window.Token, abortToken));
        for (int i = 0; i < spec.SettingFlips.Count; i++)
            work.Add(FlipAsync(i, spec.SettingFlips[i], window.Token, abortToken));
        List<Task> beside = [];
        if (spec.EffectiveBranchEvery > TimeSpan.Zero)
            beside.Add(BranchAsync(window.Token, abortToken));
        for (int i = 0; i < spec.Autocommit; i++)
            beside.Add(AutocommitAsync(i, window.Token, abortToken));

        List<Task> reading = [];
        int observer = 0;
        foreach (NodePlan node in nodes)
            for (int i = 0; i < spec.ObserversPerNode; i++)
                reading.Add(ObserverAsync($"o{++observer}", node, readers.Token, abortToken));
        if (spec.Uses("shared_constraint"))
            for (int i = 0; i < spec.Writers; i++)
                reading.Add(WriterAsync(i, readers.Token, abortToken));

        try
        {
            try
            {
                await Task.WhenAll(work).ConfigureAwait(false);
            }
            finally
            {
                migratorsStop = Now();
            }

            await Task.WhenAll(beside).ConfigureAwait(false);
        }
        finally
        {

            // The readers keep going for a moment, so the last commits are read while they publish.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), abortToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await readers.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(reading).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await EndAbandonedAsync(CancellationToken.None).ConfigureAwait(false);
            History.Add(Header());
            History.Flush();
        }
    }

    private async Task SetupAsync(CancellationToken abortToken)
    {
        List<string> statements = ["CREATE TABLE IF NOT EXISTS ddl_slots (slot STRING PRIMARY KEY, gen INT64 NOT NULL)"];
        foreach ((DdlTemplate template, int _) in templates)
            statements.AddRange(template.Setup(spec));
        for (int c = 0; c < spec.Autocommit; c++)
        {
            statements.Add($"CREATE TABLE ac_big_{c} (id INT64 PRIMARY KEY, v INT64)");
            for (int start = 1; start <= spec.AutocommitBigRows; start += 500)
            {
                int end = Math.Min(spec.AutocommitBigRows, start + 499);
                statements.Add($"INSERT INTO ac_big_{c} (id, v) VALUES {string.Join(", ", Enumerable.Range(start, end - start + 1).Select(i => $"({i}, {i % 997})"))}");
            }
        }

        Note($"setup: {statements.Count} statement(s) in '{database}'");
        foreach (string sql in statements)
            await SetupStatementAsync(sql, abortToken).ConfigureAwait(false);
        Note($"setup done at {DdlChecker.T(Now())}");
    }

    /// <summary>
    /// Runs one setup statement, on each node in turn until one accepts it: view, sequence and trigger DDL outside a
    /// transaction runs on the schema leader only, and a follower refuses it. A retryable refusal is retried.
    /// </summary>
    private async Task SetupStatementAsync(string sql, CancellationToken abortToken)
    {
        string last = "";
        for (int attempt = 1; attempt <= 12; attempt++)
        {
            foreach (NodePlan node in nodes)
            {
                try
                {
                    SqlAnswer answer = await client.ExecuteAsync(node, database, sql, statementTimeout, abortToken).ConfigureAwait(false);
                    if (answer.Ok)
                        return;
                    last = $"{node.Name}: {answer.Describe()}";
                    if (SqlFault.RetryableCodes.Contains(answer.Code))
                        break;
                }
                catch (DdlNoAnswerException e)
                {
                    last = e.Message;
                }
            }

            await Task.Delay(SqlFault.Backoff(attempt), abortToken).ConfigureAwait(false);
        }

        throw new DdlSetupException($"{DdlClient.Abbreviate(sql)}: {last}");
    }

    private DdlTemplate PickTemplate(Random rng)
    {
        int roll = rng.Next(templates.Sum(t => t.Weight));
        foreach ((DdlTemplate template, int weight) in templates)
        {
            if (roll < weight)
                return template;
            roll -= weight;
        }

        return templates[^1].Template;
    }

    private NodePlan PickNode(Random rng) => nodes[rng.Next(nodes.Count)];

    private async Task MigratorAsync(string name, CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        while (!stop.IsCancellationRequested)
        {
            while (paused && !stop.IsCancellationRequested)
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            if (stop.IsCancellationRequested)
                break;

            DdlTemplate template = PickTemplate(rng);
            for (int attempt = 1; ; attempt++)
            {
                Interlocked.Increment(ref inFlight);
                DdlTxnRecord record;
                try
                {
                    record = await RunMigrationAsync(template, name, attempt, rng, abort).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (abort.IsCancellationRequested)
                {
                    return;
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }

                template.OnEnd(record, registry);
                History.Add(record);

                if (!record.Aborted || !SqlFault.RetryableCodes.Contains(record.Code) || attempt > spec.Retries || stop.IsCancellationRequested)
                    break;
                await Task.Delay(SqlFault.Backoff(attempt), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task<DdlTxnRecord> RunMigrationAsync(DdlTemplate template, string clientName, int attempt, Random rng, CancellationToken abort)
    {
        NodePlan node = PickNode(rng);
        DdlTxnRecord record = new()
        {
            Id = registry.NextId(), Template = template.Name, Client = clientName, Node = node.Name, Attempt = attempt, Begin = Now(),
        };

        open[record.Id] = record;
        try
        {
            return await RunMigrationBodyAsync(template, node, record, rng, abort).ConfigureAwait(false);
        }
        finally
        {
            open.TryRemove(record.Id, out _);
        }
    }

    /// <summary>
    /// A migration that has staged a constraint on a shared table (it is in force from the statement on) and has neither
    /// sent COMMIT nor ended: its node, its id and the staging statement. The one staged longest ago, when there are
    /// several. A <c>pause-ddl-stager</c> fault freezes that node.
    /// </summary>
    public (string Node, long Id, string Sql)? FindStager()
    {
        (string Node, long Id, string Sql, double At)? best = null;
        foreach (DdlTxnRecord record in open.Values)
        {
            if (record.CommitSent || record.EndOk is not null || record.Code != "")
                continue;

            DdlWrite[] writes;
            DdlStatement[] statements;
            try
            {
                writes = record.Writes.ToArray();
                statements = record.Statements.ToArray();
            }
            catch (ArgumentException)
            {
                // The migration added to a list while it was copied; it is looked at again on the next poll.
                continue;
            }

            foreach (DdlWrite write in writes)
            {
                if (write is not { VisibleFrom: "statement", StageOk: double stagedAt } || !write.Value.Present)
                    continue;
                if (best is null || stagedAt < best.Value.At)
                {
                    string sql = statements.LastOrDefault(s => s?.Ok == stagedAt)?.Sql ?? write.Slot;
                    best = (record.Node, record.Id, sql, stagedAt);
                }
            }
        }

        return best is { } b ? (b.Node, b.Id, b.Sql) : null;
    }

    private async Task<DdlTxnRecord> RunMigrationBodyAsync(DdlTemplate template, NodePlan node, DdlTxnRecord record, Random rng, CancellationToken abort)
    {
        int roll = rng.Next(100);
        string intent = roll < spec.RollbackPercent ? "rollback" : roll < spec.RollbackPercent + spec.AbandonPercent ? "abandon" : "commit";

        DdlTxnHandle txn;
        try
        {
            txn = await client.BeginAsync(node, database, statementTimeout, abort).ConfigureAwait(false);
        }
        catch (DdlNoAnswerException e)
        {
            record.Code = "begin";
            record.Detail = e.Message;
            record.EndOk = Now();
            return record;
        }

        record.TxnId = txn.Id;
        DdlTxnContext ctx = new(record, txn, client, Now, statementTimeout, rng, registry, spec, abort);

        try
        {
            await template.RunAsync(ctx).ConfigureAwait(false);
        }
        catch (DdlStatementRefusedException e) when (e.Answer.Code == "rows")
        {
            // The statement answered, but not with the one row the body reads; the transaction is still open.
            record.Code = "rows";
            record.Detail = e.Message;
            await RollbackQuietlyAsync(record, txn).ConfigureAwait(false);
            return record;
        }
        catch (DdlStatementRefusedException e)
        {
            // A refused statement rolls the transaction back on the server.
            record.Code = e.Answer.Code;
            record.Detail = e.Message;
            record.EndOk = ctx.LastStatement.Ok;
            return record;
        }
        catch (DdlNoAnswerException e)
        {
            record.Code = "no-answer";
            record.Detail = e.Message;
            await RollbackQuietlyAsync(record, txn).ConfigureAwait(false);
            return record;
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            record.Code = "driver";
            record.Detail = $"{e.GetType().Name}: {e.Message}";
            await RollbackQuietlyAsync(record, txn).ConfigureAwait(false);
            return record;
        }

        if (ctx.ForceRollback)
            intent = "rollback";
        record.Intent = intent;

        switch (intent)
        {
            case "abandon":
                record.Code = "abandoned";
                abandoned.Add(txn);
                return record;

            case "rollback":
                await RollbackQuietlyAsync(record, txn).ConfigureAwait(false);
                return record;
        }

        record.CommitSent = true;
        record.EndInv = Now();
        bool unresolved = false;
        for (int tries = 1; ; tries++)
        {
            SqlAnswer commit;
            try
            {
                commit = await client.CommitAsync(txn, statementTimeout, abort).ConfigureAwait(false);
            }
            catch (DdlNoAnswerException e)
            {
                record.End = "unknown";
                record.Code = "no-answer";
                record.Detail = $"COMMIT: {e.Message}";
                return record;
            }

            if (commit.Ok)
            {
                record.End = "committed";
                record.EndOk = Now();
                record.Code = unresolved ? "" : record.Code;
                return record;
            }

            if (commit.Code == "CADB0509" && tries <= spec.Retries + 5)
            {
                unresolved = true;
                record.Detail = $"COMMIT answered CADB0509 {tries} time(s)";
                await Task.Delay(SqlFault.Backoff(tries), CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            record.Code = commit.Code;
            record.Detail = $"COMMIT: {commit.Message}";
            if (commit.Code is "CADB0502" or "CADB0504" or "CADB0565" || (commit.Code == "CADB0400" && !unresolved))
            {
                record.End = "aborted";
                record.EndOk = Now();
            }
            else
            {
                record.End = "unknown";
            }

            return record;
        }
    }

    private async Task RollbackQuietlyAsync(DdlTxnRecord record, DdlTxnHandle txn)
    {
        record.EndInv ??= Now();
        try
        {
            SqlAnswer answer = await client.RollbackAsync(txn, statementTimeout, CancellationToken.None).ConfigureAwait(false);
            record.EndOk = Now();
            if (!answer.Ok && record.Code.Length == 0)
                record.Detail = $"ROLLBACK: {answer.Describe()}";
        }
        catch (DdlNoAnswerException e)
        {
            record.Detail = (record.Detail + $"; ROLLBACK: {e.Message}").TrimStart(';', ' ');
        }
    }

    private async Task EndAbandonedAsync(CancellationToken cancellationToken)
    {
        int ended = 0;
        while (abandoned.TryTake(out DdlTxnHandle? txn))
        {
            try
            {
                await client.RollbackAsync(txn, statementTimeout, cancellationToken).ConfigureAwait(false);
                ended++;
            }
            catch (DdlNoAnswerException)
            {
            }
        }

        if (ended > 0)
            Note($"rolled back {ended} abandoned transaction(s) at the end of the run");
    }

    private List<DdlProbe> ProbesOf(DdlTemplate template, bool all)
    {
        try
        {
            return template.Probes(spec, registry, all).ToList();
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    private async Task<DdlObservation> ProbeAsync(DdlProbe probe, NodePlan node, string clientName, string db, CancellationToken abort)
    {
        DdlObservation obs = new()
        {
            Slot = probe.Slot, Probe = probe.Name, Node = node.Name, Client = clientName, OpensTable = probe.OpensTable,
            AbsentFenced = probe.AbsentFenced, Inv = Now(),
        };

        try
        {
            SqlAnswer answer = await client.ExecuteAsync(node, db, probe.Text, probeTimeout, abort).ConfigureAwait(false);
            obs.Ok = Now();
            try
            {
                probe.Interpret(answer, obs);
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException)
            {
                obs.Kind = "error";
                obs.Code = "driver";
                obs.Detail = $"{e.GetType().Name}: {e.Message} — {DdlClient.Abbreviate(probe.Sql)}";
            }
        }
        catch (DdlNoAnswerException e)
        {
            obs.Ok = Now();
            obs.Kind = "error";
            obs.Code = "no-answer";
            obs.Detail = e.Message;
        }

        return obs;
    }

    private async Task ObserverAsync(string name, NodePlan node, CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        List<DdlTemplate> probing = templates.Select(t => t.Template).Where(t => t is not SharedConstraintTemplate).ToList();
        if (probing.Count == 0)
            return;

        while (!stop.IsCancellationRequested)
        {
            List<DdlProbe> probes = ProbesOf(probing[rng.Next(probing.Count)], all: false);
            if (probes.Count == 0)
            {
                await Delay(50, stop).ConfigureAwait(false);
                continue;
            }

            DdlObservation obs;
            try
            {
                obs = await ProbeAsync(probes[rng.Next(probes.Count)], node, name, database, abort).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            History.Add(obs);
            await Delay(obs.Code == "no-answer" ? 200 : spec.ObserverPauseMs, stop).ConfigureAwait(false);
        }
    }

    private static async Task Delay(int ms, CancellationToken stop)
    {
        if (ms <= 0)
            return;
        try
        {
            await Task.Delay(ms, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task WriterAsync(int index, CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        long sequence = 0;
        while (!stop.IsCancellationRequested)
        {
            IReadOnlyList<string> kinds = spec.ConstraintKinds.Count > 0 ? spec.ConstraintKinds : SharedConstraintTemplate.Kinds;
            string breaks = rng.Next(4) == 0 ? "none" : kinds[rng.Next(kinds.Count)];
            long id = (index + 1) * 1_000_000_000_000L + ++sequence;
            (string v, string w, string p) = breaks switch
            {
                "ck" => ("1500", "1", "1"),
                "nn" => ("5", "NULL", "1"),
                "fk" => ("5", "1", "-7"),
                _ => (rng.Next(1000).ToString(), "1", (1 + rng.Next(10)).ToString()),
            };

            NodePlan node = PickNode(rng);
            DdlWriteAttempt write = new() { Writer = $"w{index + 1}", Node = node.Name, Breaks = breaks, Inv = Now() };
            try
            {
                SqlAnswer answer = await client.ExecuteAsync(node, database, $"INSERT INTO ddl_cw (id, v, w, p) VALUES ({id}, {v}, {w}, {p})", statementTimeout, abort).ConfigureAwait(false);
                write.Ok = Now();
                write.Answered = true;
                write.Accepted = answer.Ok;
                write.Code = answer.Ok ? "" : answer.Code;
                write.Detail = answer.Ok ? "" : answer.Message;
            }
            catch (DdlNoAnswerException e)
            {
                write.Detail = e.Message;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            History.Add(write);

            // The row leaves at once: a row that breaks a constraint would make the next staging of it fail.
            if (write.Accepted || !write.Answered)
                await DeleteRowAsync(id, rng, abort).ConfigureAwait(false);

            await Delay(spec.WriterPauseMs, stop).ConfigureAwait(false);
        }
    }

    private async Task DeleteRowAsync(long id, Random rng, CancellationToken abort)
    {
        for (int attempt = 1; attempt <= 8; attempt++)
        {
            try
            {
                SqlAnswer answer = await client.ExecuteAsync(PickNode(rng), database, $"DELETE FROM ddl_cw WHERE id = {id}", statementTimeout, abort).ConfigureAwait(false);
                if (answer.Ok)
                    return;
            }
            catch (DdlNoAnswerException)
            {
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await Task.Delay(SqlFault.Backoff(attempt), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task AutocommitAsync(int index, CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        bool indexed = false;
        for (int n = 1; !stop.IsCancellationRequested; n++)
        {
            // A setting flip needs a schema that only its own transactions move.
            while (paused && !stop.IsCancellationRequested)
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            if (stop.IsCancellationRequested)
                break;

            Interlocked.Increment(ref inFlight);
            try
            {
                await AutoAsync(index, rng, $"table:ac_{index}_{n}", true, $"CREATE TABLE ac_{index}_{n} (id INT64 PRIMARY KEY, v INT64)", stop, abort).ConfigureAwait(false);
                if (n > 2)
                    await AutoAsync(index, rng, $"table:ac_{index}_{n - 2}", false, $"DROP TABLE IF EXISTS ac_{index}_{n - 2} FORCE", stop, abort).ConfigureAwait(false);
                if (n % 5 == 0)
                {
                    bool ok = indexed
                        ? await AutoAsync(index, rng, $"index:ac_big_{index}_ix", false, $"DROP INDEX ac_big_{index}_ix ON ac_big_{index}", stop, abort).ConfigureAwait(false)
                        : await AutoAsync(index, rng, $"index:ac_big_{index}_ix", true, $"CREATE INDEX ac_big_{index}_ix ON ac_big_{index} (v)", stop, abort).ConfigureAwait(false);
                    if (ok)
                        indexed = !indexed;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }

            await Delay(spec.AutocommitPauseMs, stop).ConfigureAwait(false);
        }
    }

    private async Task<bool> AutoAsync(int index, Random rng, string obj, bool creates, string sql, CancellationToken stop, CancellationToken abort)
    {
        for (int attempt = 1; ; attempt++)
        {
            NodePlan node = PickNode(rng);
            DdlAutoRecord record = new() { Client = $"a{index + 1}", Node = node.Name, Sql = sql, Object = obj, Creates = creates, Inv = Now() };
            try
            {
                SqlAnswer answer = await client.ExecuteAsync(node, database, sql, statementTimeout, abort).ConfigureAwait(false);
                record.Ok = Now();
                record.Code = answer.Ok ? "" : answer.Code;
                record.Detail = answer.Ok ? "" : answer.Message;
            }
            catch (DdlNoAnswerException e)
            {
                record.Detail = e.Message;
            }

            History.Add(record);
            if (record.Ok is not null && record.Code.Length == 0)
                return true;
            if (attempt >= 5 || stop.IsCancellationRequested || (record.Ok is not null && !SqlFault.RetryableCodes.Contains(record.Code)))
                return false;
            await Task.Delay(SqlFault.Backoff(attempt), abort).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One setting flip. The migrators and the autocommit client pause, and the ones in flight finish. Then: a
    /// transaction T1 creates a table; the setting goes off on every node; T1 creates a second table, which must stay as
    /// invisible as the first (T1 keeps the rule it began with); T1 ends as the flip says, and both tables must be there
    /// on every node, or neither, as its answer says; a transaction T2 begun now creates a table and rolls back, and the
    /// table must stay (with the setting off a schema statement commits at once); the setting goes on again; a
    /// transaction T3 creates a table and rolls back, and the table must be gone. The end state reads all four again.
    /// </summary>
    private async Task FlipAsync(int index, DdlFlipSpec flip, CancellationToken stop, CancellationToken abort)
    {
        try
        {
            // A flip whose time has passed runs at once (Task.Delay reads -1 ms as forever).
            TimeSpan wait = DurationParser.Parse(flip.At) - clock.Elapsed;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Random rng = NewRandom();
        string prefix = $"fl{index}";
        DdlFlipRecord record = new() { Index = index, Prefix = prefix, Outcome = flip.Outcome, Start = Now() };
        Note($"setting flip {index}: pausing the migrators");
        paused = true;
        try
        {
            Stopwatch drain = Stopwatch.StartNew();
            while (Volatile.Read(ref inFlight) > 0 && drain.Elapsed < statementTimeout * 3)
                await Task.Delay(100, abort).ConfigureAwait(false);

            NodePlan a = PickNode(rng), b = nodes[(nodes.ToList().IndexOf(a) + 1) % nodes.Count], c = PickNode(rng);
            DdlTxnHandle? t1 = await FlipStepAsync(record, "T1 begin", a, () => client.BeginAsync(a, database, statementTimeout, abort)).ConfigureAwait(false);
            if (t1 is null)
                return;

            await FlipSqlAsync(record, "T1 creates a table", t1, $"CREATE TABLE {prefix}_a (id INT64 PRIMARY KEY)", abort).ConfigureAwait(false);
            await FlipSqlAsync(record, "T1 writes it", t1, $"INSERT INTO {prefix}_a (id) VALUES (1)", abort).ConfigureAwait(false);

            if (!await SetTransactionalDdlAsync(record, b, false, abort).ConfigureAwait(false))
                return;
            DateTime offAt = DateTime.UtcNow;

            await FlipSqlAsync(record, "T1 creates a table with the setting off", t1, $"CREATE TABLE {prefix}_b (id INT64 PRIMARY KEY)", abort).ConfigureAwait(false);
            await FlipSqlAsync(record, "T1 writes it", t1, $"INSERT INTO {prefix}_b (id) VALUES (1)", abort).ConfigureAwait(false);
            foreach (NodePlan node in nodes)
                foreach (string table in new[] { "a", "b" })
                    History.Add(await FlipProbeAsync($"fl:{index}:{table}", $"{prefix}_{table} before T1 ends", $"SELECT COUNT(*) FROM {prefix}_{table}", node, "absent", abort).ConfigureAwait(false));

            // T1 ends before T2 begins: T2's schema statement commits at once and would move the schema under T1, whose
            // COMMIT is then refused (CADB0502), as the setting's documentation says.
            record.StraddleEnd = await EndStraddleAsync(record, t1, flip.Outcome == "commit", abort).ConfigureAwait(false);
            string? straddle = record.StraddleEnd switch { "committed" => "present", "aborted" => "absent", _ => null };
            if (straddle is not null)
                foreach (NodePlan node in nodes)
                    foreach (string table in new[] { "a", "b" })
                        History.Add(await FlipProbeAsync($"fl:{index}:{table}", $"{prefix}_{table} after T1 ended", $"SELECT COUNT(*) FROM {prefix}_{table}", node, straddle, abort).ConfigureAwait(false));

            DdlTxnHandle? t2 = await FlipStepAsync(record, "T2 begin, setting off", c, () => client.BeginAsync(c, database, statementTimeout, abort)).ConfigureAwait(false);
            if (t2 is not null)
            {
                await FlipSqlAsync(record, "T2 creates a table", t2, $"CREATE TABLE {prefix}_c (id INT64 PRIMARY KEY)", abort).ConfigureAwait(false);
                await FlipStepAsync(record, "T2 rolls back", c, () => client.RollbackAsync(t2, statementTimeout, abort)).ConfigureAwait(false);
                foreach (NodePlan node in nodes)
                    History.Add(await AwaitFlipProbeAsync($"fl:{index}:c", $"{prefix}_c after T2 rolled back", $"SELECT COUNT(*) FROM {prefix}_c", node, "present", abort).ConfigureAwait(false));
            }

            TimeSpan hold = DurationParser.Parse(flip.Hold) - (DateTime.UtcNow - offAt);
            if (hold > TimeSpan.Zero)
                await Task.Delay(hold, abort).ConfigureAwait(false);

            if (!await SetTransactionalDdlAsync(record, b, true, abort).ConfigureAwait(false))
                return;

            DdlTxnHandle? t3 = await FlipStepAsync(record, "T3 begin, setting on", c, () => client.BeginAsync(c, database, statementTimeout, abort)).ConfigureAwait(false);
            if (t3 is not null)
            {
                await FlipSqlAsync(record, "T3 creates a table", t3, $"CREATE TABLE {prefix}_e (id INT64 PRIMARY KEY)", abort).ConfigureAwait(false);
                await FlipStepAsync(record, "T3 rolls back", c, () => client.RollbackAsync(t3, statementTimeout, abort)).ConfigureAwait(false);
                foreach (NodePlan node in nodes)
                    History.Add(await FlipProbeAsync($"fl:{index}:e", $"{prefix}_e after T3 rolled back", $"SELECT COUNT(*) FROM {prefix}_e", node, "absent", abort).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            paused = false;
            record.End = Now();
            flipsDone[index] = record;
            History.Add(record);
            Note($"setting flip {index}: done, the straddling transaction {record.StraddleEnd}");
        }
    }

    private async Task<string> EndStraddleAsync(DdlFlipRecord record, DdlTxnHandle t1, bool commit, CancellationToken abort)
    {
        DdlFlipStep step = new() { Name = commit ? "T1 commits" : "T1 rolls back", Node = t1.Node.Name, Inv = Now() };
        record.Steps.Add(step);
        try
        {
            SqlAnswer answer = commit
                ? await client.CommitAsync(t1, statementTimeout, abort).ConfigureAwait(false)
                : await client.RollbackAsync(t1, statementTimeout, abort).ConfigureAwait(false);
            for (int tries = 1; commit && !answer.Ok && answer.Code == "CADB0509" && tries <= 10; tries++)
            {
                await Task.Delay(SqlFault.Backoff(tries), abort).ConfigureAwait(false);
                answer = await client.CommitAsync(t1, statementTimeout, abort).ConfigureAwait(false);
            }

            step.Ok = Now();
            step.Answered = true;
            step.Passed = answer.Ok || SqlFault.RetryableCodes.Contains(answer.Code);
            step.Code = answer.Ok ? "" : answer.Code;
            step.Detail = answer.Ok ? "" : answer.Message;
            if (!commit)
                return "aborted";
            if (answer.Ok)
                return "committed";
            return answer.Code is "CADB0502" or "CADB0504" or "CADB0565" or "CADB0400" ? "aborted" : "unknown";
        }
        catch (DdlNoAnswerException e)
        {
            step.Detail = e.Message;
            return commit ? "unknown" : "aborted";
        }
    }

    private async Task<T?> FlipStepAsync<T>(DdlFlipRecord record, string name, NodePlan node, Func<Task<T>> action) where T : class
    {
        DdlFlipStep step = new() { Name = name, Node = node.Name, Inv = Now() };
        record.Steps.Add(step);
        try
        {
            T result = await action().ConfigureAwait(false);
            step.Ok = Now();
            step.Answered = true;
            if (result is SqlAnswer answer)
            {
                step.Passed = answer.Ok;
                step.Code = answer.Ok ? "" : answer.Code;
                step.Detail = answer.Ok ? "" : answer.Message;
            }
            else
            {
                step.Passed = true;
            }

            return result;
        }
        catch (DdlNoAnswerException e)
        {
            step.Detail = e.Message;
            return null;
        }
    }

    private Task<SqlAnswer?> FlipSqlAsync(DdlFlipRecord record, string name, DdlTxnHandle txn, string sql, CancellationToken abort) =>
        FlipStepAsync(record, name, txn.Node, () => client.ExecuteAsync(txn, sql, statementTimeout, abort));

    /// <summary>Sets <c>transactional_ddl_enabled</c> on one node and waits until every node reports the value.</summary>
    private async Task<bool> SetTransactionalDdlAsync(DdlFlipRecord record, NodePlan node, bool on, CancellationToken abort)
    {
        string value = on ? "true" : "false";
        SqlAnswer? set = await FlipStepAsync(record, $"setting {value}", node,
            () => client.ExecuteAsync(node, database, $"SET CLUSTER SETTING transactional_ddl_enabled = {value}", statementTimeout, abort)).ConfigureAwait(false);
        if (set is not { Ok: true })
            return false;

        DdlFlipStep wait = new() { Name = $"setting {value} on every node", Node = "all", Inv = Now() };
        record.Steps.Add(wait);
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(30))
        {
            int agree = 0;
            foreach (NodePlan n in nodes)
            {
                try
                {
                    SqlAnswer answer = await client.ExecuteAsync(n, database, "SHOW CLUSTER SETTINGS", statementTimeout, abort).ConfigureAwait(false);
                    if (answer.Ok && answer.Rows.Any(r => r.Length > 1 && SqlRest.Canonical(r[0]) == "transactional_ddl_enabled" && SqlRest.Canonical(r[1]) == value))
                        agree++;
                }
                catch (DdlNoAnswerException)
                {
                }
            }

            if (agree == nodes.Count)
            {
                wait.Ok = Now();
                wait.Answered = wait.Passed = true;
                return true;
            }

            await Task.Delay(250, abort).ConfigureAwait(false);
        }

        wait.Detail = $"not every node reported transactional_ddl_enabled = {value} within 30 s";
        return false;
    }

    private async Task<DdlObservation> FlipProbeAsync(string slot, string name, string sql, NodePlan node, string expect, CancellationToken abort)
    {
        DdlProbe probe = new(slot, name, sql, OpensTable: true, AbsentFenced: false, (answer, obs) =>
        {
            if (!answer.Ok)
            {
                obs.Code = answer.Code;
                obs.Kind = answer.Code == DdlTemplate.TableMissing ? "absent" : "error";
                obs.Detail = answer.Message;
                return;
            }

            obs.Kind = "present";
        });
        DdlObservation obs = await ProbeAsync(probe, node, "flip", database, abort).ConfigureAwait(false);
        obs.Expect = expect;
        return obs;
    }

    /// <summary>A probe that waits up to 15 s for the expected value, for a change that applies on each node in turn.</summary>
    private async Task<DdlObservation> AwaitFlipProbeAsync(string slot, string name, string sql, NodePlan node, string expect, CancellationToken abort)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (true)
        {
            DdlObservation obs = await FlipProbeAsync(slot, name, sql, node, expect, abort).ConfigureAwait(false);
            if (obs.Kind == expect || timer.Elapsed > TimeSpan.FromSeconds(15))
                return obs;
            await Task.Delay(250, abort).ConfigureAwait(false);
        }
    }

    /// <summary>Forks a branch of the database at an interval while the migrations commit, reads every slot in it once,
    /// and drops it. The branch is one instant of the source, so each read is judged at the window of the fork.</summary>
    private async Task BranchAsync(CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        for (int n = 1; ; n++)
        {
            try
            {
                await Task.Delay(spec.EffectiveBranchEvery, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            NodePlan node = PickNode(rng);
            string name = $"{database}_br{n}";
            DdlBranchRecord branch = new() { Name = name, Node = node.Name, Inv = Now() };
            try
            {
                SqlAnswer answer = await client.ExecuteAsync(node, database, $"CREATE DATABASE {name} BRANCH FROM {database}", statementTimeout, abort).ConfigureAwait(false);
                branch.Ok = Now();
                branch.Created = answer.Ok;
                branch.Code = answer.Ok ? "" : answer.Code;
                branch.Detail = answer.Ok ? "" : answer.Message;
            }
            catch (DdlNoAnswerException e)
            {
                branch.Detail = e.Message;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            History.Add(branch);
            if (!branch.Created)
                continue;

            foreach ((DdlTemplate template, int _) in templates)
            {
                foreach (DdlProbe probe in ProbesOf(template, all: true))
                {
                    DdlObservation obs;
                    try
                    {
                        obs = await ProbeAsync(probe, node, "branch", name, abort).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    obs.Branch = name;
                    obs.Inv = branch.Inv;
                    obs.Ok = branch.Ok!.Value;
                    History.Add(obs);
                }
            }

            try
            {
                await client.ExecuteAsync(node, database, $"DROP DATABASE {name}", statementTimeout, abort).ConfigureAwait(false);
            }
            catch (DdlNoAnswerException e)
            {
                Note($"branch {name} was not dropped: {e.Message}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Reads the quiescent cluster back: waits until no transaction holds the DDL lock, reads every slot the run touched
    /// on every node until two reads <see cref="DdlSpec.StableSeconds"/> apart agree everywhere, and requires each node to
    /// accept a schema change. The reads go to the history as final observations.
    /// </summary>
    public async Task VerifyEndStateAsync(IReadOnlyList<NodePlan> allNodes, CancellationToken cancellationToken)
    {
        DdlEndRecord end = new();
        TimeSpan converge = TimeSpan.FromSeconds(spec.ConvergeTimeoutSeconds);

        List<NodePlan> live = [];
        foreach (NodePlan node in allNodes)
        {
            try
            {
                if ((await client.ExecuteAsync(node, database, "SELECT 1", TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false)).Ok)
                    live.Add(node);
            }
            catch (DdlNoAnswerException)
            {
            }
        }

        end.Nodes = live.Select(n => n.Name).ToList();
        if (live.Count == 0)
        {
            end.Failures.Add("no node answers SQL; the end state could not be read");
            History.Add(end);
            History.Flush();
            return;
        }

        await EndAbandonedAsync(cancellationToken).ConfigureAwait(false);
        await WaitForLockFreeAsync(live, end, converge, cancellationToken).ConfigureAwait(false);
        await ReadFinalAsync(live, end, converge, cancellationToken).ConfigureAwait(false);
        await CheckAcceptsDdlAsync(live, end, converge, cancellationToken).ConfigureAwait(false);

        History.Add(end);
        History.Flush();
    }

    private async Task WaitForLockFreeAsync(List<NodePlan> live, DdlEndRecord end, TimeSpan converge, CancellationToken cancellationToken)
    {
        Stopwatch timer = Stopwatch.StartNew();
        string holders = "";
        while (true)
        {
            try
            {
                SqlAnswer answer = await client.ExecuteAsync(live[0], database, "SHOW CLUSTER TRANSACTIONS", statementTimeout, cancellationToken).ConfigureAwait(false);
                if (answer.Ok)
                {
                    int id = IndexOf(answer, "transaction_id"), db = IndexOf(answer, "database_name"), lockCol = IndexOf(answer, "holds_ddl_lock"), sql = IndexOf(answer, "last_sql");
                    List<string> held = answer.Rows
                        .Where(r => lockCol >= 0 && r[lockCol].ValueKind == JsonValueKind.True && (db < 0 || SqlRest.Canonical(r[db]) == database))
                        .Select(r => $"{SqlRest.Canonical(r[id])} ({(sql >= 0 ? DdlClient.Abbreviate(SqlRest.Canonical(r[sql])) : "")})").ToList();
                    if (held.Count == 0)
                    {
                        end.LockFreeAfterSeconds = Math.Round(timer.Elapsed.TotalSeconds, 1);
                        return;
                    }

                    holders = string.Join("; ", held);
                }
                else
                {
                    holders = answer.Describe();
                }
            }
            catch (DdlNoAnswerException e)
            {
                holders = e.Message;
            }

            if (timer.Elapsed > converge)
            {
                end.Failures.Add($"a transaction still holds the DDL lock {timer.Elapsed.TotalSeconds:0} s after the run: {holders}");
                return;
            }

            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }
    }

    private static int IndexOf(SqlAnswer answer, string column)
    {
        for (int i = 0; i < answer.Columns.Count; i++)
            if (string.Equals(answer.Columns[i], column, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    /// <summary>Every probe of the end state: each template's, over every slot the run touched; the setting flips' tables;
    /// and the autocommit client's objects that should still exist, plus the last ones it dropped.</summary>
    private List<(DdlProbe Probe, string? Expect)> FinalProbes()
    {
        List<(DdlProbe, string?)> probes = [];
        foreach ((DdlTemplate template, int _) in templates)
            probes.AddRange(ProbesOf(template, all: true).Select(p => (p, (string?)null)));

        foreach (DdlFlipRecord flip in flipsDone.Values)
        {
            string? straddle = flip.StraddleEnd switch { "committed" => "present", "aborted" => "absent", _ => null };
            foreach ((string table, string? expect) in new[] { ("a", straddle), ("b", straddle), ("c", "present"), ("e", "absent") })
                probes.Add((CountProbe($"fl:{flip.Index}:{table}", $"{flip.Prefix}_{table} at the end", $"{flip.Prefix}_{table}", DdlTemplate.TableMissing), expect));
        }

        List<DdlAutoRecord> autos = History.Snapshot().OfType<DdlAutoRecord>().ToList();
        List<IGrouping<string, DdlAutoRecord>> objects = autos.GroupBy(a => a.Object).ToList();
        foreach (IGrouping<string, DdlAutoRecord> ops in objects.Where(g => DdlChecker.ExpectedAutocommit(g.OrderBy(a => a.Inv).ToList()) != "absent")
                     .Concat(objects.Where(g => g.Key.StartsWith("table:", StringComparison.Ordinal)).TakeLast(20)).Distinct())
        {
            string[] parts = ops.Key.Split(':');
            probes.Add(parts[0] == "table"
                ? (CountProbe($"ac:{ops.Key}", "autocommit table", parts[1], DdlTemplate.TableMissing), null)
                : (IndexProbe($"ac:{ops.Key}", parts[1]), null));
        }

        return probes;
    }

    private static DdlProbe CountProbe(string slot, string name, string table, string missing) =>
        new(slot, name, $"SELECT COUNT(*) FROM {table}", OpensTable: true, AbsentFenced: false, (answer, obs) =>
        {
            if (!answer.Ok)
            {
                obs.Code = answer.Code;
                obs.Kind = answer.Code == missing ? "absent" : "error";
                obs.Detail = answer.Message;
                return;
            }

            obs.Kind = "present";
        });

    private static DdlProbe IndexProbe(string slot, string index)
    {
        string table = index[..index.LastIndexOf("_ix", StringComparison.Ordinal)];
        return new DdlProbe(slot, "autocommit index",
            $"SELECT (SELECT COUNT(*) FROM {table}@{{FORCE_INDEX={index}}} WHERE v >= 0) AS ni, (SELECT COUNT(*) FROM {table}) AS n",
            OpensTable: true, AbsentFenced: true, (answer, obs) =>
            {
                if (!answer.Ok)
                {
                    obs.Code = answer.Code;
                    obs.Kind = answer.Code == DdlTemplate.UnknownIndex ? "absent" : "error";
                    obs.Detail = answer.Message;
                    return;
                }

                long ni = answer.Rows[0][0].GetInt64(), n = answer.Rows[0][1].GetInt64();
                obs.Kind = ni == n ? "present" : "partial";
                obs.Detail = ni == n ? "" : $"{ni} index entries for {n} rows";
            });
    }

    private static string Canonical(DdlObservation obs) =>
        $"{obs.Kind}|{obs.Tag}|{obs.Extra}|{(obs.List is null ? "" : string.Join(",", obs.List))}|{obs.Count}";

    private async Task ReadFinalAsync(List<NodePlan> live, DdlEndRecord end, TimeSpan converge, CancellationToken cancellationToken)
    {
        Stopwatch timer = Stopwatch.StartNew();
        List<(DdlProbe Probe, string? Expect)> probes = FinalProbes();
        Dictionary<string, string>? previous = null;
        List<DdlObservation> round = [];

        while (true)
        {
            round = [];
            Dictionary<string, string> now = new(StringComparer.Ordinal);
            foreach ((DdlProbe probe, string? expect) in probes)
            {
                foreach (NodePlan node in live)
                {
                    DdlObservation obs = await ProbeAsync(probe, node, "final", database, cancellationToken).ConfigureAwait(false);
                    obs.Final = true;
                    obs.Expect = expect;
                    round.Add(obs);
                    now[$"{probe.Slot}|{probe.Name}|{node.Name}"] = Canonical(obs);
                }
            }

            bool settled = round.All(o => o.Kind != "error")
                           && previous is not null && previous.Count == now.Count && previous.All(kv => now.GetValueOrDefault(kv.Key) == kv.Value)
                           && round.GroupBy(o => $"{o.Slot}|{o.Probe}").All(g => g.Select(Canonical).Distinct().Count() == 1);
            if (settled)
            {
                end.ConvergedAfterSeconds = Math.Round(timer.Elapsed.TotalSeconds, 1);
                break;
            }

            if (timer.Elapsed > converge)
            {
                end.Failures.Add($"the nodes did not show one settled end state within {converge.TotalSeconds:0} s");
                break;
            }

            previous = now;
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, spec.StableSeconds)), cancellationToken).ConfigureAwait(false);
        }

        foreach (DdlObservation obs in round)
            History.Add(obs);
        Note($"end state: {probes.Count} probe(s) on {live.Count} node(s), {round.Count(o => o.Kind == "error")} unreadable");
    }

    private async Task CheckAcceptsDdlAsync(List<NodePlan> live, DdlEndRecord end, TimeSpan converge, CancellationToken cancellationToken)
    {
        Stopwatch timer = Stopwatch.StartNew();
        foreach (NodePlan node in live)
        {
            string last = "";
            while (true)
            {
                try
                {
                    SqlAnswer answer = await client.ExecuteAsync(node, database, $"CREATE TABLE IF NOT EXISTS ddl_after_{node.Name} (id INT64 PRIMARY KEY)", statementTimeout, cancellationToken).ConfigureAwait(false);
                    if (answer.Ok)
                        break;
                    last = answer.Describe();
                }
                catch (DdlNoAnswerException e)
                {
                    last = e.Message;
                }

                if (timer.Elapsed > converge)
                {
                    end.Failures.Add($"{node.Name} still refuses a schema change {timer.Elapsed.TotalSeconds:0} s after the run: {last}");
                    return;
                }

                await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
            }
        }

        end.AcceptsDdlAfterSeconds = Math.Round(timer.Elapsed.TotalSeconds, 1);
    }

    public void Dispose()
    {
        client.Dispose();
        History.Dispose();
    }
}

public sealed class DdlSetupException : Exception
{
    public DdlSetupException(string message) : base(message)
    {
    }
}
