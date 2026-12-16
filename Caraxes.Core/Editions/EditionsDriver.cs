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
using Caraxes.Core.Ddl;
using Caraxes.Core.Nemesis;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Editions;

/// <summary>
/// Runs the <c>editions:</c> block of a scenario beside its workload, from the host, over every node's REST port, on one
/// clock. Each lane has a database, one operator and a group of clients:
/// <list type="bullet">
/// <item>The operator runs migrations one after another: the edition block on a random node, a time with two live
/// editions, then a completion, a rollback or a deadline. A statement that a fault cuts off is run again until it answers,
/// as the CamusDB documentation tells an operator to do.</item>
/// <item>A writer sends each statement as a client of the previous edition, of no edition, or of the new edition, to a
/// random node. Its read, and the write that follows it, can go through two different editions.</item>
/// <item>A reader reads rows, the whole table, a sum, the indexes and the view through each group.</item>
/// </list>
/// <see cref="EditionTimeline"/> judges which answers were possible, and <see cref="EditionLedger"/> judges the rows.
/// After the workload, <see cref="VerifyEndStateAsync"/> reads every node and runs one more migration without load.
/// </summary>
public sealed partial class EditionsDriver : IDisposable
{
    private const long Balance = 100;

    private const string NoAnswer = "no-answer";

    /// <summary>Answers that a client retries: a conflict, a node that catches up, a retryable refusal. The write did not
    /// happen.</summary>
    private static readonly HashSet<string> Retryable = new(StringComparer.Ordinal) { "CADB0502", "CADB0503", "CADB0504" };

    /// <summary>The refusals of a COMMIT that say the block did not commit.</summary>
    private static readonly HashSet<string> DefiniteCommitRefusals =
        new(StringComparer.Ordinal) { "CADB0502", "CADB0503", "CADB0504", "CADB0565", "CADB0400", "CADB0855", "CADB0856", "CADB0857" };

    /// <summary>The refusals of a schema statement that a fault or another statement explains.</summary>
    private static readonly HashSet<string> ExpectedDdlCodes =
        new(StringComparer.Ordinal) { "CADB0502", "CADB0503", "CADB0504", "CADB0509", "CADB0534", "CADB0565", "CADB0855", "CADB0856", NoAnswer };

    private readonly EditionsSpec spec;

    private readonly string workloadDatabase;

    private readonly IReadOnlyList<NodePlan> nodes;

    private readonly DdlClient client = new();

    private readonly Stopwatch clock = Stopwatch.StartNew();

    private readonly TimeSpan startAfter;

    private readonly TimeSpan runFor;

    private readonly TimeSpan statementTimeout;

    private readonly TimeSpan ddlTimeout;

    private readonly List<Lane> lanes = [];

    private readonly EditionsHistory history;

    private readonly Lock findingsGate = new();

    private readonly EditionsResult result = new();

    private readonly ConcurrentDictionary<(string Phase, string Operation), ConcurrentBag<double>> latencies = new();

    private readonly ConcurrentDictionary<string, long> readsByGroup = new();

    private readonly ConcurrentDictionary<string, long> explained = new();

    private readonly ConcurrentDictionary<string, long> transient = new();

    private long rowsChecked;

    private double loadEnd;

    private int seed;

    public EditionsDriver(EditionsSpec spec, string workloadDatabase, string workloadWarmup, string workloadDuration,
        IReadOnlyList<NodePlan> nodes, string? historyPath, int seed)
    {
        this.spec = spec;
        this.workloadDatabase = workloadDatabase;
        this.nodes = nodes;
        this.seed = seed;
        startAfter = spec.EffectiveStartAfter(workloadWarmup);
        runFor = spec.EffectiveRunFor(workloadDuration);
        statementTimeout = TimeSpan.FromSeconds(spec.StatementTimeoutSeconds);
        ddlTimeout = TimeSpan.FromSeconds(spec.DdlTimeoutSeconds);
        history = new EditionsHistory(historyPath);
        Gate = new EditionPhaseGate { Now = Now };
        for (int i = 0; i < spec.Lanes; i++)
            lanes.Add(new Lane(this, $"lane{i + 1}", i == 0 && spec.ShareWorkloadDatabase ? workloadDatabase : $"{workloadDatabase}_ed{i + 1}"));
    }

    /// <summary>Where the <c>edition-phase</c> faults wait for a migration.</summary>
    public EditionPhaseGate Gate { get; }

    public string? SetupError { get; private set; }

    public double Now() => clock.Elapsed.TotalMilliseconds;

    private Random NewRandom() => new(Interlocked.Increment(ref seed) * 7919);

    private NodePlan PickNode(Random rng) => nodes[rng.Next(nodes.Count)];

    private void Note(string text)
    {
        history.Add(new { t = "note", at = Now(), text });
        Console.WriteLine($"    editions: {text}");
    }

    private static string T(double ms) => $"{ms / 1000:0.0} s";

    /// <summary>Records a violation, or with <paramref name="graded"/> false a finding that does not fail the run.</summary>
    private void Report(Lane lane, string cls, string message, bool graded = true)
    {
        double at = Now();
        EditionFinding finding = new() { Lane = lane.Name, Class = cls, At = at, Phase = lane.Phase, Message = message };
        history.Add(new { t = graded ? "violation" : "finding", at, lane = lane.Name, cls, phase = lane.Phase, states = lane.Timeline.Describe(at, at), message });
        lock (findingsGate)
        {
            Dictionary<string, int> counts = graded ? result.ViolationCounts : result.FindingCounts;
            List<EditionFinding> list = graded ? result.Violations : result.Findings;
            int n = counts[cls] = counts.GetValueOrDefault(cls) + 1;
            if (n <= 40)
                list.Add(finding);
            if (n <= 3)
                Console.WriteLine($"    editions: {(graded ? "VIOLATION" : "finding")} {cls} at {T(at)} in {lane.Name} ({lane.Phase}): {message}");
        }
    }

    /// <summary>Runs the lanes. <paramref name="stopToken"/> stops them early (the workload ended);
    /// <paramref name="abortToken"/> cancels the statements in flight.</summary>
    public async Task RunAsync(CancellationToken stopToken, CancellationToken abortToken)
    {
        try
        {
            foreach (Lane lane in lanes)
                await SetupAsync(lane, abortToken).ConfigureAwait(false);
        }
        catch (DdlSetupException e)
        {
            SetupError = e.Message;
            Note($"setup failed: {e.Message}");
            return;
        }

        Note($"setup done at {T(Now())}");
        TimeSpan wait = startAfter - clock.Elapsed;
        if (wait > TimeSpan.Zero)
            await DelayAsync((int)wait.TotalMilliseconds, stopToken).ConfigureAwait(false);

        using CancellationTokenSource window = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        window.CancelAfter(runFor);
        using CancellationTokenSource clients = CancellationTokenSource.CreateLinkedTokenSource(abortToken);

        Note($"{lanes.Count} lane(s) of {spec.Rows} rows, {spec.Writers} writer(s) and {spec.Readers} reader(s) each, for {runFor.TotalSeconds:0} s");
        List<Task> operators = [], working = [];
        foreach (Lane lane in lanes)
        {
            lane.LastCommitAt = Now();
            operators.Add(OperatorAsync(lane, window.Token, abortToken));
            for (int i = 0; i < spec.Writers; i++)
                working.Add(WriterAsync(lane, clients.Token, abortToken));
            for (int i = 0; i < spec.Readers; i++)
                working.Add(ReaderAsync(lane, nodes[i % nodes.Count], clients.Token, abortToken));
        }

        try
        {
            // The clients go on until the last migration ended, so that its ending has load too.
            await Task.WhenAll(operators).ConfigureAwait(false);
        }
        finally
        {
            await clients.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(working).ConfigureAwait(false);
            loadEnd = Now();
            foreach (Lane lane in lanes)
                lane.NoteStall(Now());
            history.Flush();
        }
    }

    private static async Task DelayAsync(int ms, CancellationToken stop)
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

    private async Task SetupAsync(Lane lane, CancellationToken cancellationToken)
    {
        if (lane.Database != workloadDatabase)
            await SetupStatementAsync(workloadDatabase, $"CREATE DATABASE {lane.Database}", cancellationToken).ConfigureAwait(false);
        foreach (string sql in EditionShape.Initial.CreateSql())
            await SetupStatementAsync(lane.Database, sql, cancellationToken).ConfigureAwait(false);
        for (int start = 1; start <= spec.Rows; start += 250)
            await SetupStatementAsync(lane.Database,
                EditionShape.Initial.InsertSql(Enumerable.Range(start, Math.Min(250, spec.Rows - start + 1)).Select(i => ((long)i, (long)i)), Balance),
                cancellationToken).ConfigureAwait(false);

        lane.Current = lane.Timeline.Open(new EditionSpan { Kind = EditionPhaseKind.Stable, Edition = "base", Shape = EditionShape.Initial, From = 0 });
    }

    private async Task SetupStatementAsync(string database, string sql, CancellationToken cancellationToken)
    {
        string last = "";
        for (int attempt = 1; attempt <= 12; attempt++)
        {
            foreach (NodePlan node in nodes)
            {
                (SqlAnswer? answer, string code, string message) = await SendAsync(node, database, sql, ddlTimeout, cancellationToken).ConfigureAwait(false);
                if (answer is not null)
                    return;
                last = $"{node.Name}: {code} {message}";
                if (Retryable.Contains(code))
                    break;
            }

            await Task.Delay(SqlFault.Backoff(attempt), cancellationToken).ConfigureAwait(false);
        }

        throw new DdlSetupException($"{DdlClient.Abbreviate(sql)}: {last}");
    }

    /// <summary>Sends one autocommit statement. The answer is null when the node refused it or did not answer, and the code
    /// then says which.</summary>
    private async Task<(SqlAnswer? Answer, string Code, string Message)> SendAsync(
        NodePlan node, string database, string sql, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            SqlAnswer answer = await client.ExecuteAsync(node, database, sql, timeout, cancellationToken).ConfigureAwait(false);
            return answer.Ok ? (answer, "", "") : (null, answer.Code.Length > 0 ? answer.Code : "no-code", answer.Message);
        }
        catch (DdlNoAnswerException e)
        {
            return (null, NoAnswer, e.Message);
        }
    }

    private async Task<(SqlAnswer? Answer, string Code, string Message)> SendAsync(
        DdlTxnHandle txn, string sql, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            SqlAnswer answer = await client.ExecuteAsync(txn, sql, timeout, cancellationToken).ConfigureAwait(false);
            return answer.Ok ? (answer, "", "") : (null, answer.Code.Length > 0 ? answer.Code : "no-code", answer.Message);
        }
        catch (DdlNoAnswerException e)
        {
            return (null, NoAnswer, e.Message);
        }
    }

    private async Task<DdlTxnHandle?> BeginAsync(NodePlan node, string database, CancellationToken cancellationToken)
    {
        try
        {
            return await client.BeginAsync(node, database, statementTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (DdlNoAnswerException)
        {
            return null;
        }
    }

    private async Task RollbackQuietlyAsync(DdlTxnHandle txn)
    {
        try
        {
            await client.RollbackAsync(txn, statementTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (DdlNoAnswerException)
        {
        }
    }

    public void Dispose()
    {
        history.Dispose();
        client.Dispose();
    }

    /// <summary>One database and what the driver knows about it.</summary>
    private sealed class Lane
    {
        private readonly EditionsDriver driver;

        private readonly Lock gate = new();

        public Lane(EditionsDriver driver, string name, string database)
        {
            this.driver = driver;
            Name = name;
            Database = database;
            Ledger = new EditionLedger(driver.spec.Rows, (cls, text) => driver.Report(this, cls, text));
        }

        public string Name { get; }

        public string Database { get; }

        public EditionTimeline Timeline { get; } = new();

        public EditionLedger Ledger { get; }

        /// <summary>The span that the operator believes in. With an undecided COMMIT, others are open too.</summary>
        public EditionSpan Current { get; set; } = null!;

        /// <summary>What the operator does, for the latency table and the reports.</summary>
        public volatile string Phase = "stable";

        /// <summary>The clients use the new edition only: the old version of the application stopped.</summary>
        public volatile bool OnlyNew;

        /// <summary>The last edition that left service, with its shape: a client that did not notice still names it.</summary>
        public (string Edition, EditionShape Shape)? Retired { get; set; }

        /// <summary>The edition of a block that is open and whose COMMIT was not sent: nothing can select it yet.</summary>
        public (string Edition, EditionShape Shape)? Upcoming { get; set; }

        /// <summary>A block whose COMMIT did not commit, or did not answer: the next BEGIN EDITION decides.</summary>
        public (EditionPlan Plan, EditionSpan Span, bool Definite, EditionMigrationRecord Record)? Doubt { get; set; }

        /// <summary>The record of the migration that is live, when there is one.</summary>
        public EditionMigrationRecord? LiveRecord { get; set; }

        public int Gen { get; set; }

        public double LastCommitAt { get; set; }

        public double LongestStall { get; private set; }

        public string LongestStallAt { get; private set; } = "";

        public string Named(string? edition) => edition is null ? Database : $"{Database}@{edition}";

        public void NoteCommit(double at)
        {
            lock (gate)
            {
                NoteStallLocked(at);
                if (at > LastCommitAt)
                    LastCommitAt = at;
            }
        }

        public void NoteStall(double at)
        {
            lock (gate)
                NoteStallLocked(at);
        }

        private void NoteStallLocked(double at)
        {
            if (at - LastCommitAt <= LongestStall)
                return;
            LongestStall = at - LastCommitAt;
            LongestStallAt = $"{Name}, from {T(LastCommitAt)} to {T(at)}, {Phase} at its end";
        }
    }
}
