/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Ddl;

/// <summary>A statement of a migration was refused: the server ended the transaction with it.</summary>
public sealed class DdlStatementRefusedException : Exception
{
    public DdlStatementRefusedException(SqlAnswer answer, string sql) : base($"{answer.Describe()} — {DdlClient.Abbreviate(sql)}")
    {
        Answer = answer;
    }

    public SqlAnswer Answer { get; }
}

/// <summary>
/// What a template body works with: its migration's record and transaction, and the driver's shared state. Every
/// statement goes through <see cref="ExecAsync"/>, which records it. A refusal ends the transaction on the server (a
/// failed statement rolls it back), so it throws.
/// </summary>
public sealed class DdlTxnContext
{
    private readonly DdlClient client;

    private readonly Func<double> now;

    private readonly TimeSpan timeout;

    public DdlTxnContext(
        DdlTxnRecord record, DdlTxnHandle txn, DdlClient client, Func<double> now, TimeSpan timeout, Random rng,
        DdlRegistry registry, DdlSpec spec, CancellationToken cancellationToken)
    {
        Record = record;
        Txn = txn;
        this.client = client;
        this.now = now;
        this.timeout = timeout;
        Rng = rng;
        Registry = registry;
        Spec = spec;
        CancellationToken = cancellationToken;
    }

    public DdlTxnRecord Record { get; }

    public DdlTxnHandle Txn { get; }

    public Random Rng { get; }

    public DdlRegistry Registry { get; }

    public DdlSpec Spec { get; }

    public CancellationToken CancellationToken { get; }

    public long Id => Record.Id;

    /// <summary>Set by a body that must not commit (a destructive drop that only a ROLLBACK may end).</summary>
    public bool ForceRollback { get; set; }

    public async Task<SqlAnswer> ExecAsync(string sql)
    {
        bool ddl = SqlRest.RouteFor(sql) == "/execute-sql-ddl";
        DdlStatement statement = new() { Sql = DdlClient.Abbreviate(sql), Inv = now() };
        Record.Statements.Add(statement);
        if (ddl && Record.FirstDdlInv is null)
            Record.FirstDdlInv = statement.Inv;

        SqlAnswer answer = await client.ExecuteAsync(Txn, sql, timeout, CancellationToken).ConfigureAwait(false);
        statement.Ok = now();
        statement.Code = answer.Ok ? "" : answer.Code;

        if (!answer.Ok)
            throw new DdlStatementRefusedException(answer, sql);

        if (ddl && Record.FirstDdlOk is null)
            Record.FirstDdlOk = statement.Ok;

        return answer;
    }

    /// <summary>The single value of a one-row, one-column answer.</summary>
    public async Task<JsonElement> ScalarAsync(string sql)
    {
        SqlAnswer answer = await ExecAsync(sql).ConfigureAwait(false);
        if (answer.Rows.Count != 1 || answer.Rows[0].Length < 1)
            throw new DdlStatementRefusedException(answer with { Ok = false, Code = "rows", Message = $"{answer.Rows.Count} row(s)" }, sql);
        return answer.Rows[0][0];
    }

    public void Write(string slot, DdlValue value) => Record.Writes.Add(new DdlWrite { Slot = slot, Value = value });

    /// <summary>A change that other transactions meet from its statement on. Recorded before the statement runs, because
    /// a statement that fails may still have shown it for a moment; <see cref="StagedAsync"/> fills in its times.</summary>
    public async Task StagedAsync(string slot, DdlValue value, string sql)
    {
        DdlWrite write = new() { Slot = slot, Value = value, VisibleFrom = "statement" };
        Record.Writes.Add(write);
        try
        {
            await ExecAsync(sql).ConfigureAwait(false);
        }
        finally
        {
            write.StageInv = LastStatement.Inv;
            write.StageOk = LastStatement.Ok;
        }
    }

    public DdlStatement LastStatement => Record.Statements[^1];
}

/// <summary>
/// What one probe reads: a slot, the statement, how its answer becomes an observation, and whether the statement opens a
/// table that every migration of the slot changes (and so waits for a pending change set instead of reading around it).
/// </summary>
public sealed record DdlProbe(string Slot, string Name, string Sql, bool OpensTable, bool AbsentFenced, Action<SqlAnswer, DdlObservation> Interpret)
{
    /// <summary>Builds the statement again for each run of the probe, for a probe that writes a row of its own.</summary>
    public Func<string>? Fresh { get; init; }

    public string Text => Fresh?.Invoke() ?? Sql;
}

/// <summary>
/// The driver's shared view of what the migrations made: chain epochs, the tables of <c>create_fill</c>, and what each
/// slot is believed to hold, so a body picks a statement that should apply. A belief can be wrong (a COMMIT without an
/// answer, a race); then the statement is refused and the migration ends without effect, which the checker accepts.
/// </summary>
public sealed class DdlRegistry
{
    private long nextId;

    private readonly Lock gate = new();

    private readonly Dictionary<string, int> chainEpochs = [];

    private readonly SortedSet<string> chainKeys = new(StringComparer.Ordinal);

    private readonly List<long> fillAttempts = [];

    private readonly List<long> fillLive = [];

    private readonly ConcurrentDictionary<string, bool> beliefs = new(StringComparer.Ordinal);

    private long observerSequence;

    public long NextId() => Interlocked.Increment(ref nextId);

    public long NextProbeKey() => Interlocked.Increment(ref observerSequence);

    /// <summary>Notes that a migration works on epoch <paramref name="epoch"/> of <paramref name="lane"/> (a chain key
    /// <c>cv:0</c>), so the observers read it.</summary>
    public void NoteChain(string lane, int epoch)
    {
        lock (gate)
        {
            chainKeys.Add($"{lane}:{epoch}");
            if (!chainEpochs.TryGetValue(lane, out int known) || epoch > known)
                chainEpochs[lane] = epoch;
        }
    }

    public int ChainEpoch(string lane)
    {
        lock (gate)
            return chainEpochs.TryGetValue(lane, out int epoch) ? epoch : 0;
    }

    public IReadOnlyList<string> ChainKeys()
    {
        lock (gate)
            return chainKeys.ToList();
    }

    public void NoteFillAttempt(long id)
    {
        lock (gate)
            fillAttempts.Add(id);
    }

    public void NoteFillLive(long id, bool live)
    {
        lock (gate)
        {
            fillLive.Remove(id);
            if (live)
                fillLive.Add(id);
        }
    }

    public int FillLiveCount
    {
        get
        {
            lock (gate)
                return fillLive.Count;
        }
    }

    /// <summary>The oldest table believed live, which the next drop takes; it leaves the list until the drop ends.</summary>
    public long? TakeOldestFill()
    {
        lock (gate)
        {
            if (fillLive.Count == 0)
                return null;
            long oldest = fillLive[0];
            fillLive.RemoveAt(0);
            return oldest;
        }
    }

    /// <summary>The tables of <c>create_fill</c> to probe: every one when <paramref name="all"/>, else the recent ones
    /// and the live ones.</summary>
    public IReadOnlyList<long> FillTargets(bool all)
    {
        lock (gate)
            return all ? fillAttempts.ToList() : fillAttempts.TakeLast(24).Union(fillLive).ToList();
    }

    public bool Believes(string slot) => beliefs.TryGetValue(slot, out bool present) && present;

    public void Believe(string slot, bool present) => beliefs[slot] = present;
}

/// <summary>A kind of migration: the objects it starts from, the transaction it runs, and the probes that read it.</summary>
public abstract class DdlTemplate
{
    public abstract string Name { get; }

    /// <summary>Autocommit statements that create the template's starting objects, before the migrators start.</summary>
    public abstract IEnumerable<string> Setup(DdlSpec spec);

    /// <summary>The body of one migration, between BEGIN and COMMIT.</summary>
    public abstract Task RunAsync(DdlTxnContext ctx);

    /// <summary>Updates the driver's beliefs once a migration ended.</summary>
    public virtual void OnEnd(DdlTxnRecord record, DdlRegistry registry)
    {
    }

    /// <summary>The probes to run now; with <paramref name="all"/>, every slot the run ever touched.</summary>
    public abstract IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all);

    public static DdlTemplate Create(string name) => name switch
    {
        "chain_view" => new ChainViewTemplate("chain_view", "cv", lockFirst: true),
        "chain_view_unlocked" => new ChainViewTemplate("chain_view_unlocked", "cu", lockFirst: false),
        "chain_cols" => new ChainColsTemplate(),
        "swap" => new SwapTemplate(),
        "rename" => new RenameTemplate(),
        "create_fill" => new CreateFillTemplate(),
        "drop_rollback" => new KeepTemplate(),
        "shared_index" => new SharedIndexTemplate(),
        "shared_constraint" => new SharedConstraintTemplate(),
        "objects" => new ObjectsTemplate(),
        _ => throw new DdlSpecException($"unknown ddl template '{name}'"),
    };

    /// <summary>What a slot holds before any migration: the starting objects of the setup, or nothing.</summary>
    public static DdlValue InitialValue(string slot)
    {
        string kind = slot.Split(':')[0];
        return kind switch
        {
            "sw" or "kp" => new DdlValue(true, 0),
            "rn" => new DdlValue(true, 0, "0"),
            _ => new DdlValue(false),
        };
    }

    /// <summary>Whether a slot is a chain (a list the checker reads as a whole) rather than a register.</summary>
    public static bool IsChainSlot(string slot) => slot.StartsWith("cv:", StringComparison.Ordinal)
                                                  || slot.StartsWith("cu:", StringComparison.Ordinal)
                                                  || slot.StartsWith("cc:", StringComparison.Ordinal);

    /// <summary>Whether a chain slot starts out existing (epoch 0, made by the setup).</summary>
    public static bool ChainExistsInitially(string slot) => slot.EndsWith(":0", StringComparison.Ordinal);

    protected static long Long(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetInt64(),
        JsonValueKind.String => long.Parse(value.GetString()!, CultureInfo.InvariantCulture),
        _ => throw new FormatException($"not a number: {value.GetRawText()}"),
    };

    protected static long? NullableLong(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : Long(value);

    protected static string Values(IEnumerable<string> tuples) => string.Join(", ", tuples);

    /// <summary>Reads a missing relation as absent, any other refusal as no observation.</summary>
    protected static bool Absent(SqlAnswer answer, DdlObservation obs, params string[] codes)
    {
        if (answer.Ok)
            return false;

        obs.Code = answer.Code;
        if (codes.Contains(answer.Code))
        {
            obs.Kind = "absent";
            return true;
        }

        obs.Kind = "error";
        obs.Detail = answer.Message;
        return true;
    }

    protected static void Partial(DdlObservation obs, string detail)
    {
        obs.Kind = "partial";
        obs.Detail = detail;
    }

    protected static string Chance(Random rng, int percent, string yes, string no) => rng.Next(100) < percent ? yes : no;

    public const string TableMissing = "CADB0011";
    public const string UnknownColumn = "CADB0404";
    public const string UnknownIndex = "CADB0405";
    public const string FunctionNotFound = "CADB0407";
    public const string ViewMissing = "CADB0523";
    public const string SequenceMissing = "CADB0543";
}

/// <summary>
/// <c>chain_view</c>: a list register held in the schema alone. Each migration reads the list a view returns, replaces the
/// view with the list plus its own id, and inserts a row keyed by its id (so no two migrations conflict on data). Only the
/// DDL lock and the base-version check order the migrations, so two commits that read the same list are a lost schema
/// update. The first statement is a COMMENT on the rows table, which takes the lock before the read and puts the rows
/// table in every change set, so a reader of it waits for the publish. <c>chain_view_unlocked</c> reads the view before
/// its first schema statement: schema pins cover tables, not views, so only the documented PostgreSQL rule orders it.
/// </summary>
public sealed class ChainViewTemplate : DdlTemplate
{
    private readonly string name;

    private readonly string prefix;

    private readonly bool lockFirst;

    public ChainViewTemplate(string name, string prefix, bool lockFirst)
    {
        this.name = name;
        this.prefix = prefix;
        this.lockFirst = lockFirst;
    }

    public override string Name => name;

    private string View(int lane, int epoch) => $"{prefix}_{lane}_{epoch}";

    private string Rows(int lane, int epoch) => $"{prefix}_rows_{lane}_{epoch}";

    private string Lane(int lane) => $"{prefix}:{lane}";

    public override IEnumerable<string> Setup(DdlSpec spec)
    {
        for (int lane = 0; lane < spec.ChainLanes; lane++)
        {
            yield return $"CREATE TABLE {Rows(lane, 0)} (id INT64 PRIMARY KEY)";
            yield return $"CREATE VIEW {View(lane, 0)} AS SELECT '' AS l";
            yield return $"INSERT INTO ddl_slots (slot, gen) VALUES ('{Lane(lane)}', 0)";
        }
    }

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        int lane = ctx.Rng.Next(ctx.Spec.ChainLanes);
        ctx.Record.Variant = lockFirst ? "lock-first" : "read-first";
        int epoch = (int)Long(await ctx.ScalarAsync($"SELECT gen FROM ddl_slots WHERE slot = '{Lane(lane)}'").ConfigureAwait(false));
        ctx.Registry.NoteChain(Lane(lane), epoch);

        string comment = $"COMMENT ON TABLE {Rows(lane, epoch)} IS 'm{ctx.Id}'";
        if (lockFirst)
            await ctx.ExecAsync(comment).ConfigureAwait(false);

        List<long> list = ParseList((await ctx.ScalarAsync($"SELECT l FROM {View(lane, epoch)}").ConfigureAwait(false)).GetString());

        if (!lockFirst)
            await ctx.ExecAsync(comment).ConfigureAwait(false);

        if (list.Count >= ctx.Spec.ChainLength)
        {
            int next = epoch + 1;
            ctx.Registry.NoteChain(Lane(lane), next);
            ctx.Record.Variant += ", new chain";
            await ctx.ExecAsync($"CREATE TABLE {Rows(lane, next)} (id INT64 PRIMARY KEY)").ConfigureAwait(false);
            await ctx.ExecAsync($"CREATE VIEW {View(lane, next)} AS SELECT ',{ctx.Id}' AS l").ConfigureAwait(false);
            await ctx.ExecAsync($"INSERT INTO {Rows(lane, next)} (id) VALUES ({ctx.Id})").ConfigureAwait(false);
            await ctx.ExecAsync($"UPDATE ddl_slots SET gen = {next} WHERE slot = '{Lane(lane)}'").ConfigureAwait(false);
            ctx.Record.ChainKey = $"{Lane(lane)}:{next}";
            ctx.Record.ChainRead = [];
            return;
        }

        string body = string.Concat(list.Append(ctx.Id).Select(id => $",{id}"));
        await ctx.ExecAsync($"CREATE OR REPLACE VIEW {View(lane, epoch)} AS SELECT '{body}' AS l").ConfigureAwait(false);
        await ctx.ExecAsync($"INSERT INTO {Rows(lane, epoch)} (id) VALUES ({ctx.Id})").ConfigureAwait(false);
        ctx.Record.ChainKey = $"{Lane(lane)}:{epoch}";
        ctx.Record.ChainRead = list;
    }

    public static List<long> ParseList(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToList();

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        IEnumerable<string> keys = all
            ? registry.ChainKeys().Where(k => k.StartsWith(prefix + ":", StringComparison.Ordinal))
                .Union(Enumerable.Range(0, spec.ChainLanes).Select(l => $"{Lane(l)}:0"))
            : Enumerable.Range(0, spec.ChainLanes).Select(l => $"{Lane(l)}:{registry.ChainEpoch(Lane(l))}");

        foreach (string key in keys)
        {
            string[] parts = key.Split(':');
            int lane = int.Parse(parts[1], CultureInfo.InvariantCulture), epoch = int.Parse(parts[2], CultureInfo.InvariantCulture);
            yield return new DdlProbe(key, "chain", $"SELECT l, (SELECT COUNT(*) FROM {Rows(lane, epoch)}) AS n FROM {View(lane, epoch)}",
                OpensTable: true, AbsentFenced: false, (answer, obs) =>
                {
                    if (Absent(answer, obs, TableMissing, ViewMissing))
                        return;
                    obs.Kind = "list";
                    obs.List = ParseList(answer.Rows[0][0].GetString());
                    obs.Count = Long(answer.Rows[0][1]);
                });
        }
    }
}

/// <summary>
/// <c>chain_cols</c>: a list register held in a table's columns. Each migration reads the columns of the table (a read
/// that pins its layout), then adds a column named for its id. The read comes before the first schema statement, so this
/// is the check of the pins: the first schema statement must refuse a transaction whose earlier read no longer holds.
/// </summary>
public sealed class ChainColsTemplate : DdlTemplate
{
    public override string Name => "chain_cols";

    private static string Table(int lane, int epoch) => $"cc_{lane}_{epoch}";

    private static string Lane(int lane) => $"cc:{lane}";

    public override IEnumerable<string> Setup(DdlSpec spec)
    {
        for (int lane = 0; lane < spec.ChainLanes; lane++)
        {
            yield return $"CREATE TABLE {Table(lane, 0)} (id INT64 PRIMARY KEY)";
            yield return $"INSERT INTO {Table(lane, 0)} (id) VALUES (0)";
            yield return $"INSERT INTO ddl_slots (slot, gen) VALUES ('{Lane(lane)}', 0)";
        }
    }

    public static List<long> ParseColumns(IEnumerable<string> columns) =>
        columns.Where(c => c.Length > 1 && c[0] == 'c' && c.Skip(1).All(char.IsDigit))
            .Select(c => long.Parse(c[1..], CultureInfo.InvariantCulture)).ToList();

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        int lane = ctx.Rng.Next(ctx.Spec.ChainLanes);
        ctx.Record.Variant = "read-first";
        int epoch = (int)Long(await ctx.ScalarAsync($"SELECT gen FROM ddl_slots WHERE slot = '{Lane(lane)}'").ConfigureAwait(false));
        ctx.Registry.NoteChain(Lane(lane), epoch);

        SqlAnswer row = await ctx.ExecAsync($"SELECT * FROM {Table(lane, epoch)} WHERE id = 0").ConfigureAwait(false);
        List<long> list = ParseColumns(row.Columns);

        if (list.Count >= ctx.Spec.ChainLength)
        {
            int next = epoch + 1;
            ctx.Registry.NoteChain(Lane(lane), next);
            ctx.Record.Variant += ", new chain";
            await ctx.ExecAsync($"CREATE TABLE {Table(lane, next)} (id INT64 PRIMARY KEY, c{ctx.Id} INT64)").ConfigureAwait(false);
            await ctx.ExecAsync($"INSERT INTO {Table(lane, next)} (id) VALUES (0)").ConfigureAwait(false);
            await ctx.ExecAsync($"UPDATE ddl_slots SET gen = {next} WHERE slot = '{Lane(lane)}'").ConfigureAwait(false);
            ctx.Record.ChainKey = $"{Lane(lane)}:{next}";
            ctx.Record.ChainRead = [];
            return;
        }

        await ctx.ExecAsync($"ALTER TABLE {Table(lane, epoch)} ADD COLUMN c{ctx.Id} INT64").ConfigureAwait(false);
        ctx.Record.ChainKey = $"{Lane(lane)}:{epoch}";
        ctx.Record.ChainRead = list;
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        IEnumerable<string> keys = all
            ? registry.ChainKeys().Where(k => k.StartsWith("cc:", StringComparison.Ordinal))
                .Union(Enumerable.Range(0, spec.ChainLanes).Select(l => $"{Lane(l)}:0"))
            : Enumerable.Range(0, spec.ChainLanes).Select(l => $"{Lane(l)}:{registry.ChainEpoch(Lane(l))}");

        foreach (string key in keys)
        {
            string[] parts = key.Split(':');
            int lane = int.Parse(parts[1], CultureInfo.InvariantCulture), epoch = int.Parse(parts[2], CultureInfo.InvariantCulture);
            yield return new DdlProbe(key, "columns", $"SELECT * FROM {Table(lane, epoch)} WHERE id = 0",
                OpensTable: true, AbsentFenced: false, (answer, obs) =>
                {
                    if (Absent(answer, obs, TableMissing))
                        return;
                    obs.Kind = "list";
                    obs.List = ParseColumns(answer.Columns);
                });
        }
    }
}

/// <summary>
/// <c>swap</c>: the blue/green table swap. A new table is filled with generation <c>m</c>, the live table is dropped, and
/// the new one takes its name, in one transaction. A reader of the live name must always find one whole generation: the
/// drop puts the old table in the change set, so a reader waits for the publish and then resolves the name again.
/// </summary>
public sealed class SwapTemplate : DdlTemplate
{
    public override string Name => "swap";

    public static long Size(long generation) => generation == 0 ? 5 : 3 + generation % 13;

    public override IEnumerable<string> Setup(DdlSpec spec)
    {
        for (int k = 0; k < spec.SwapSlots; k++)
        {
            yield return $"CREATE TABLE sw_{k} (id INT64 PRIMARY KEY, gen INT64 NOT NULL, size INT64 NOT NULL)";
            yield return $"INSERT INTO sw_{k} (id, gen, size) VALUES {Values(Enumerable.Range(1, (int)Size(0)).Select(i => $"({i}, 0, {Size(0)})"))}";
        }
    }

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        int k = ctx.Rng.Next(ctx.Spec.SwapSlots);
        long size = Size(ctx.Id);
        string force = Chance(ctx.Rng, 70, " FORCE", "");
        ctx.Record.Variant = force.Length > 0 ? "drop force" : "drop";

        await ctx.ExecAsync($"CREATE TABLE sw_{k}_m{ctx.Id} (id INT64 PRIMARY KEY, gen INT64 NOT NULL, size INT64 NOT NULL)").ConfigureAwait(false);
        await ctx.ExecAsync($"INSERT INTO sw_{k}_m{ctx.Id} (id, gen, size) VALUES {Values(Enumerable.Range(1, (int)size).Select(i => $"({i}, {ctx.Id}, {size})"))}").ConfigureAwait(false);
        await ctx.ExecAsync($"DROP TABLE sw_{k}{force}").ConfigureAwait(false);
        await ctx.ExecAsync($"ALTER TABLE sw_{k}_m{ctx.Id} RENAME TO sw_{k}").ConfigureAwait(false);
        ctx.Write($"sw:{k}", new DdlValue(true, ctx.Id));
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        for (int k = 0; k < spec.SwapSlots; k++)
            yield return new DdlProbe($"sw:{k}", "live", $"SELECT gen, COUNT(*) AS c, MIN(size) AS a, MAX(size) AS b FROM sw_{k} GROUP BY gen",
                OpensTable: true, AbsentFenced: false, (answer, obs) =>
                {
                    if (Absent(answer, obs, TableMissing))
                        return;
                    if (answer.Rows.Count != 1)
                    {
                        Partial(obs, $"{answer.Rows.Count} generations: {string.Join("; ", answer.Rows.Select(r => string.Join(",", r.Select(SqlRest.Canonical))))}");
                        return;
                    }

                    long gen = Long(answer.Rows[0][0]), count = Long(answer.Rows[0][1]), min = Long(answer.Rows[0][2]), max = Long(answer.Rows[0][3]);
                    obs.Tag = gen;
                    if (count != Size(gen) || min != count || max != count)
                        Partial(obs, $"generation m{gen} with {count} of {Size(gen)} rows (size {min}-{max})");
                    else
                        obs.Kind = "present";
                });
    }
}

/// <summary>
/// <c>rename</c>: a table moves through the names <c>rn_k_0</c>, <c>rn_k_1</c>, <c>rn_k_2</c> by way of <c>rn_k_mid</c>,
/// and its column through <c>c0</c>, <c>c1</c>, <c>c2</c>, in one transaction that also moves a pointer row. The middle
/// name must never be visible, a name must never show the column of another, and the pointer must agree with the name.
/// </summary>
public sealed class RenameTemplate : DdlTemplate
{
    public override string Name => "rename";

    public override IEnumerable<string> Setup(DdlSpec spec)
    {
        for (int k = 0; k < spec.RenameSlots; k++)
        {
            yield return $"CREATE TABLE rn_{k}_0 (id INT64 PRIMARY KEY, c0 INT64, m INT64)";
            yield return $"INSERT INTO rn_{k}_0 (id, c0, m) VALUES (1, 0, 0)";
            yield return $"CREATE TABLE rn_{k}_ptr (id INT64 PRIMARY KEY, idx INT64, m INT64)";
            yield return $"INSERT INTO rn_{k}_ptr (id, idx, m) VALUES (1, 0, 0)";
        }
    }

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        int k = ctx.Rng.Next(ctx.Spec.RenameSlots);
        await ctx.ExecAsync($"COMMENT ON TABLE rn_{k}_ptr IS 'm{ctx.Id}'").ConfigureAwait(false);
        long i = Long(await ctx.ScalarAsync($"SELECT idx FROM rn_{k}_ptr WHERE id = 1").ConfigureAwait(false));
        long j = (i + 1) % 3;
        ctx.Record.Variant = $"{i} to {j}";

        await ctx.ExecAsync($"ALTER TABLE rn_{k}_{i} RENAME TO rn_{k}_mid").ConfigureAwait(false);
        await ctx.ExecAsync($"ALTER TABLE rn_{k}_mid RENAME COLUMN c{i} TO c{j}").ConfigureAwait(false);
        await ctx.ExecAsync($"ALTER TABLE rn_{k}_mid RENAME TO rn_{k}_{j}").ConfigureAwait(false);
        await ctx.ExecAsync($"UPDATE rn_{k}_{j} SET m = {ctx.Id}, c{j} = {j} WHERE id = 1").ConfigureAwait(false);
        await ctx.ExecAsync($"UPDATE rn_{k}_ptr SET idx = {j}, m = {ctx.Id} WHERE id = 1").ConfigureAwait(false);
        ctx.Write($"rn:{k}", new DdlValue(true, ctx.Id, j.ToString(CultureInfo.InvariantCulture)));
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        for (int k = 0; k < spec.RenameSlots; k++)
        {
            int slot = k;
            for (int n = 0; n < 3; n++)
            {
                int at = n;
                yield return new DdlProbe($"rn:{slot}", $"name {at}",
                    $"SELECT m, c{at} AS c, (SELECT idx FROM rn_{slot}_ptr WHERE id = 1) AS p, (SELECT m FROM rn_{slot}_ptr WHERE id = 1) AS pm FROM rn_{slot}_{at}",
                    OpensTable: true, AbsentFenced: false, (answer, obs) =>
                    {
                        obs.Extra = at.ToString(CultureInfo.InvariantCulture);
                        if (!answer.Ok && answer.Code == UnknownColumn)
                        {
                            obs.Code = answer.Code;
                            Partial(obs, $"rn_{slot}_{at} without its column c{at}: {answer.Message}");
                            return;
                        }

                        if (Absent(answer, obs, TableMissing))
                            return;
                        if (answer.Rows.Count != 1)
                        {
                            Partial(obs, $"rn_{slot}_{at} holds {answer.Rows.Count} rows");
                            return;
                        }

                        long m = Long(answer.Rows[0][0]);
                        long? c = NullableLong(answer.Rows[0][1]), p = NullableLong(answer.Rows[0][2]), pm = NullableLong(answer.Rows[0][3]);
                        obs.Tag = m;
                        if (c != at || p != at || pm != m)
                            Partial(obs, $"rn_{slot}_{at} written by m{m} holds c{at} = {c?.ToString() ?? "NULL"}, and the pointer says rn_{slot}_{p} by m{pm}");
                        else
                            obs.Kind = "present";
                    });
            }

            yield return new DdlProbe($"rn:{slot}", "name mid", $"SELECT m FROM rn_{slot}_mid", OpensTable: true, AbsentFenced: false,
                (answer, obs) =>
                {
                    obs.Extra = "mid";
                    if (Absent(answer, obs, TableMissing))
                        return;
                    Partial(obs, $"the middle name rn_{slot}_mid is visible (written by m{(answer.Rows.Count > 0 ? SqlRest.Canonical(answer.Rows[0][0]) : "?")})");
                });
        }
    }
}

/// <summary>
/// <c>create_fill</c>: a table made whole in one transaction (rows, an index built over them, a column filled with a
/// default, a CHECK), every part of it marked with the migration's id; and, once enough exist, a transaction that drops
/// the oldest. The table is visible whole or not at all.
/// </summary>
public sealed class CreateFillTemplate : DdlTemplate
{
    public override string Name => "create_fill";

    public override IEnumerable<string> Setup(DdlSpec spec) => [];

    public static long ExpectedSum(int rows) => 3L * rows * (rows + 1) / 2;

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        if (ctx.Registry.FillLiveCount >= ctx.Spec.FillCap && ctx.Registry.TakeOldestFill() is long oldest)
        {
            string force = Chance(ctx.Rng, 70, " FORCE", "");
            ctx.Record.Variant = $"drop cf_{oldest}{force.ToLowerInvariant()}";
            ctx.Write($"cf:{oldest}", new DdlValue(false, ctx.Id));
            await ctx.ExecAsync($"DROP TABLE IF EXISTS cf_{oldest}{force}").ConfigureAwait(false);
            return;
        }

        long id = ctx.Id;
        int rows = ctx.Spec.FillRows;
        ctx.Record.Variant = "create";
        ctx.Registry.NoteFillAttempt(id);
        ctx.Write($"cf:{id}", new DdlValue(true, id));
        await ctx.ExecAsync($"CREATE TABLE cf_{id} (id INT64 PRIMARY KEY, v INT64 NOT NULL)").ConfigureAwait(false);
        await ctx.ExecAsync($"INSERT INTO cf_{id} (id, v) VALUES {Values(Enumerable.Range(1, rows).Select(i => $"({i}, {3 * i})"))}").ConfigureAwait(false);
        await ctx.ExecAsync($"CREATE INDEX cf_{id}_v ON cf_{id} (v)").ConfigureAwait(false);
        await ctx.ExecAsync($"ALTER TABLE cf_{id} ADD COLUMN d INT64 NOT NULL DEFAULT ({id})").ConfigureAwait(false);
        await ctx.ExecAsync($"ALTER TABLE cf_{id} ADD CONSTRAINT cf_{id}_ck CHECK (v >= 0)").ConfigureAwait(false);
    }

    public override void OnEnd(DdlTxnRecord record, DdlRegistry registry)
    {
        foreach (DdlWrite write in record.Writes)
        {
            long target = long.Parse(write.Slot["cf:".Length..], CultureInfo.InvariantCulture);
            if (write.Value.Present)
                registry.NoteFillLive(target, !record.Aborted);
            else
                registry.NoteFillLive(target, record.Aborted);
        }
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        int rows = spec.FillRows;
        foreach (long target in registry.FillTargets(all))
        {
            long id = target;
            yield return new DdlProbe($"cf:{id}", "whole",
                $"SELECT (SELECT COUNT(*) FROM cf_{id}) AS n, (SELECT SUM(v) FROM cf_{id}) AS s, (SELECT MIN(d) FROM cf_{id}) AS a, " +
                $"(SELECT MAX(d) FROM cf_{id}) AS b, (SELECT COUNT(*) FROM cf_{id}@{{FORCE_INDEX=cf_{id}_v}} WHERE v >= 0) AS ni",
                OpensTable: true, AbsentFenced: false, (answer, obs) =>
                {
                    if (!answer.Ok && answer.Code is UnknownIndex or UnknownColumn)
                    {
                        obs.Code = answer.Code;
                        Partial(obs, $"cf_{id} without a part: {answer.Message}");
                        return;
                    }

                    if (Absent(answer, obs, TableMissing))
                        return;

                    long n = Long(answer.Rows[0][0]);
                    long? s = NullableLong(answer.Rows[0][1]), a = NullableLong(answer.Rows[0][2]), b = NullableLong(answer.Rows[0][3]);
                    long ni = Long(answer.Rows[0][4]);
                    obs.Tag = id;
                    if (n != rows || s != ExpectedSum(rows) || a != id || b != id || ni != rows)
                        Partial(obs, $"cf_{id}: {n} of {rows} rows, sum {s?.ToString() ?? "NULL"}, d {a?.ToString() ?? "NULL"}-{b?.ToString() ?? "NULL"}, {ni} index entries");
                    else
                        obs.Kind = "present";
                });
        }
    }
}

/// <summary>
/// <c>drop_rollback</c>: a table of fixed contents with an index. Most migrations drop the table (after updating some of
/// its rows), its index or a column, and roll back: every row and index entry must stay. Some drop the table and create
/// it again with the same contents in the same transaction, and commit: a reader finds one whole generation, never none.
/// </summary>
public sealed class KeepTemplate : DdlTemplate
{
    public override string Name => "drop_rollback";

    public static long ExpectedSum(int rows) => 7L * rows * (rows + 1) / 2;

    public static long ExpectedSumD(int rows) => 11L * rows * (rows + 1) / 2;

    private const string Columns = "(id INT64 PRIMARY KEY, c INT64 NOT NULL, d INT64 NOT NULL, gen INT64 NOT NULL)";

    private static IEnumerable<string> Inserts(int k, int rows, long gen)
    {
        for (int start = 1; start <= rows; start += 500)
        {
            int end = Math.Min(rows, start + 499);
            yield return $"INSERT INTO kp_{k} (id, c, d, gen) VALUES {Values(Enumerable.Range(start, end - start + 1).Select(i => $"({i}, {7L * i}, {11L * i}, {gen})"))}";
        }
    }

    public override IEnumerable<string> Setup(DdlSpec spec)
    {
        for (int k = 0; k < spec.KeepSlots; k++)
        {
            yield return $"CREATE TABLE kp_{k} {Columns}";
            foreach (string insert in Inserts(k, spec.KeepRows, 0))
                yield return insert;
            yield return $"CREATE INDEX kp_{k}_c ON kp_{k} (c)";
        }
    }

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        int k = ctx.Rng.Next(ctx.Spec.KeepSlots);
        int pick = ctx.Rng.Next(100);

        if (pick < 30)
        {
            string force = Chance(ctx.Rng, 50, " FORCE", "");
            ctx.Record.Variant = "recreate" + force.ToLowerInvariant();
            ctx.Write($"kp:{k}", new DdlValue(true, ctx.Id));
            await ctx.ExecAsync($"DROP TABLE kp_{k}{force}").ConfigureAwait(false);
            await ctx.ExecAsync($"CREATE TABLE kp_{k} {Columns}").ConfigureAwait(false);
            foreach (string insert in Inserts(k, ctx.Spec.KeepRows, ctx.Id))
                await ctx.ExecAsync(insert).ConfigureAwait(false);
            await ctx.ExecAsync($"CREATE INDEX kp_{k}_c ON kp_{k} (c)").ConfigureAwait(false);
            return;
        }

        ctx.ForceRollback = true;
        if (pick < 60)
        {
            ctx.Record.Variant = "update, drop table, rollback";
            await ctx.ExecAsync($"UPDATE kp_{k} SET c = c + 1000000 WHERE id <= 5").ConfigureAwait(false);
            await ctx.ExecAsync($"DROP TABLE kp_{k}{Chance(ctx.Rng, 50, " FORCE", "")}").ConfigureAwait(false);
            await ctx.ExecAsync($"CREATE TABLE kp_{k}_t{ctx.Id} (id INT64 PRIMARY KEY)").ConfigureAwait(false);
        }
        else if (pick < 80)
        {
            ctx.Record.Variant = "drop index, rollback";
            await ctx.ExecAsync($"DROP INDEX kp_{k}_c ON kp_{k}").ConfigureAwait(false);
        }
        else
        {
            ctx.Record.Variant = "drop column, rollback";
            await ctx.ExecAsync($"ALTER TABLE kp_{k} DROP COLUMN d").ConfigureAwait(false);
        }
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        int rows = spec.KeepRows;
        for (int k = 0; k < spec.KeepSlots; k++)
        {
            int slot = k;
            yield return new DdlProbe($"kp:{slot}", "whole",
                $"SELECT (SELECT COUNT(*) FROM kp_{slot}) AS n, (SELECT SUM(c) FROM kp_{slot}) AS s, (SELECT MIN(gen) FROM kp_{slot}) AS a, " +
                $"(SELECT MAX(gen) FROM kp_{slot}) AS b, (SELECT COUNT(*) FROM kp_{slot}@{{FORCE_INDEX=kp_{slot}_c}} WHERE c >= 0) AS ni, " +
                $"(SELECT SUM(d) FROM kp_{slot}) AS sd",
                OpensTable: true, AbsentFenced: false, (answer, obs) =>
                {
                    if (!answer.Ok && answer.Code is UnknownIndex or UnknownColumn)
                    {
                        obs.Code = answer.Code;
                        Partial(obs, $"kp_{slot} without a part: {answer.Message}");
                        return;
                    }

                    if (Absent(answer, obs, TableMissing))
                        return;

                    long n = Long(answer.Rows[0][0]);
                    long? s = NullableLong(answer.Rows[0][1]), a = NullableLong(answer.Rows[0][2]), b = NullableLong(answer.Rows[0][3]);
                    long ni = Long(answer.Rows[0][4]);
                    long? sd = NullableLong(answer.Rows[0][5]);
                    obs.Tag = a;
                    if (n != rows || s != ExpectedSum(rows) || sd != ExpectedSumD(rows) || a != b || a is null || ni != rows)
                        Partial(obs, $"kp_{slot}: {n} of {rows} rows, sum(c) {s?.ToString() ?? "NULL"} of {ExpectedSum(rows)}, sum(d) {sd?.ToString() ?? "NULL"} of {ExpectedSumD(rows)}, " +
                                     $"gen {a?.ToString() ?? "NULL"}-{b?.ToString() ?? "NULL"}, {ni} index entries");
                    else
                        obs.Kind = "present";
                });
        }
    }
}

/// <summary>
/// <c>shared_index</c>: an index built inside a transaction on the table the workload writes (the online build stops
/// before the index is readable), then committed or rolled back; and drops of it. The index is unreadable to everyone
/// else until the COMMIT, holds an entry for each row once readable, and is gone after a ROLLBACK.
/// </summary>
public sealed class SharedIndexTemplate : DdlTemplate
{
    public override string Name => "shared_index";

    public override IEnumerable<string> Setup(DdlSpec spec) => [];

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        int k = ctx.Rng.Next(ctx.Spec.SharedIndexSlots);
        string slot = $"sx:{k}";
        if (!ctx.Registry.Believes(slot))
        {
            // Not IF NOT EXISTS: an index that a transaction killed mid-build left behind (WriteOnly, until the
            // coordinator's resume removes it) holds the name, and IF NOT EXISTS would commit nothing over it.
            ctx.Record.Variant = "create";
            ctx.Write(slot, new DdlValue(true, ctx.Id));
            await ctx.ExecAsync($"CREATE INDEX sx_{k} ON {ctx.Spec.SharedTable} ({ctx.Spec.SharedColumn})").ConfigureAwait(false);
            if (ctx.Rng.Next(2) == 0)
            {
                ctx.Record.Variant += ", comment";
                await ctx.ExecAsync($"COMMENT ON TABLE ddl_slots IS 'm{ctx.Id}'").ConfigureAwait(false);
            }

            return;
        }

        ctx.Record.Variant = "drop";
        ctx.Write(slot, new DdlValue(false, ctx.Id));
        await ctx.ExecAsync($"DROP INDEX IF EXISTS sx_{k} ON {ctx.Spec.SharedTable}").ConfigureAwait(false);
    }

    public override void OnEnd(DdlTxnRecord record, DdlRegistry registry)
    {
        foreach (DdlWrite write in record.Writes)
            if (!record.Aborted)
                registry.Believe(write.Slot, write.Value.Present);
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        for (int k = 0; k < spec.SharedIndexSlots; k++)
        {
            int slot = k;
            yield return new DdlProbe($"sx:{slot}", "index",
                $"SELECT (SELECT COUNT(*) FROM {spec.SharedTable}@{{FORCE_INDEX=sx_{slot}}} WHERE {spec.SharedColumn} > -9000000000000000000) AS ni, (SELECT COUNT(*) FROM {spec.SharedTable}) AS n",
                OpensTable: true, AbsentFenced: true, (answer, obs) =>
                {
                    if (Absent(answer, obs, UnknownIndex))
                        return;
                    long ni = Long(answer.Rows[0][0]), n = Long(answer.Rows[0][1]);
                    if (ni != n)
                        Partial(obs, $"sx_{slot} holds {ni} entries for {n} rows");
                    else
                        obs.Kind = "present";
                });
        }
    }
}

/// <summary>
/// <c>shared_constraint</c>: a CHECK, a NOT NULL or a foreign key staged on a table that the writers write. The spec
/// holds every transaction to the constraint from the statement on, not from the COMMIT, and a ROLLBACK takes it away; a
/// drop takes effect at the COMMIT. The writers' rows are the probes (see <see cref="DdlChecker"/>).
/// </summary>
public sealed class SharedConstraintTemplate : DdlTemplate
{
    public static readonly IReadOnlyList<string> Kinds = ["ck", "nn", "fk"];

    public override string Name => "shared_constraint";

    public static string RefusalCode(string kind) => kind switch
    {
        "ck" => "CADB0303",
        "nn" => "CADB0301",
        "fk" => "CADB0304",
        _ => "",
    };

    public override IEnumerable<string> Setup(DdlSpec spec)
    {
        yield return "CREATE TABLE ddl_cwp (id INT64 PRIMARY KEY)";
        yield return $"INSERT INTO ddl_cwp (id) VALUES {Values(Enumerable.Range(1, 10).Select(i => $"({i})"))}";
        yield return "CREATE TABLE ddl_cw (id INT64 PRIMARY KEY, v INT64, w INT64, p INT64)";
    }

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        IReadOnlyList<string> kinds = ctx.Spec.ConstraintKinds.Count > 0 ? ctx.Spec.ConstraintKinds : Kinds;
        string kind = kinds[ctx.Rng.Next(kinds.Count)];
        string slot = $"cw:{kind}";

        if (!ctx.Registry.Believes(slot))
        {
            ctx.Record.Variant = $"add {kind}";
            await ctx.StagedAsync(slot, new DdlValue(true, ctx.Id), kind switch
            {
                "ck" => "ALTER TABLE ddl_cw ADD CONSTRAINT cw_ck CHECK (v < 1000)",
                "nn" => "ALTER TABLE ddl_cw ALTER COLUMN w SET NOT NULL",
                _ => "ALTER TABLE ddl_cw ADD CONSTRAINT cw_fk FOREIGN KEY (p) REFERENCES ddl_cwp (id)",
            }).ConfigureAwait(false);

            // The constraint is staged and in force; a pause-ddl-stager fault looks for a migration in this window.
            if (ctx.Spec.StageHoldMs > 0)
                await Task.Delay(ctx.Spec.StageHoldMs, ctx.CancellationToken).ConfigureAwait(false);

            // A CHECK or a NOT NULL alone proposes no change set; a foreign key's step to Public joins one.
            ctx.Record.HasDelta = kind == "fk";
            if (ctx.Rng.Next(2) == 0)
            {
                ctx.Record.Variant += ", comment";
                ctx.Record.HasDelta = true;
                await ctx.ExecAsync($"COMMENT ON TABLE ddl_slots IS 'm{ctx.Id}'").ConfigureAwait(false);
            }

            return;
        }

        ctx.Record.Variant = $"drop {kind}";
        ctx.Write(slot, new DdlValue(false, ctx.Id));
        await ctx.ExecAsync(kind switch
        {
            "ck" => "ALTER TABLE ddl_cw DROP CONSTRAINT cw_ck",
            "nn" => "ALTER TABLE ddl_cw ALTER COLUMN w DROP NOT NULL",
            _ => "ALTER TABLE ddl_cw DROP CONSTRAINT cw_fk",
        }).ConfigureAwait(false);
    }

    public override void OnEnd(DdlTxnRecord record, DdlRegistry registry)
    {
        foreach (DdlWrite write in record.Writes)
            if (!record.Aborted)
                registry.Believe(write.Slot, write.Value.Present);
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all) => [];
}

/// <summary>
/// <c>objects</c>: the other kinds of schema object a transaction can create and drop: sequences, views, inline functions
/// and inline triggers, each tagged with the migration's id. None of them is a table, except the trigger's, so only the
/// trigger's probe waits for a pending change set.
/// </summary>
public sealed class ObjectsTemplate : DdlTemplate
{
    public override string Name => "objects";

    public const long SequenceStride = 1_000_000;

    public override IEnumerable<string> Setup(DdlSpec spec)
    {
        if (!spec.ObjectKinds.Contains("trg"))
            yield break;
        for (int k = 0; k < spec.ObjectSlots; k++)
            yield return $"CREATE TABLE ob_trg_t_{k} (id INT64 PRIMARY KEY, tag INT64)";
    }

    public override async Task RunAsync(DdlTxnContext ctx)
    {
        string kind = ctx.Spec.ObjectKinds[ctx.Rng.Next(ctx.Spec.ObjectKinds.Count)];
        int k = ctx.Rng.Next(ctx.Spec.ObjectSlots);
        string slot = $"ob:{kind}:{k}";
        bool present = ctx.Registry.Believes(slot);
        bool create = !present || (kind is "view" or "fn" && ctx.Rng.Next(2) == 0);
        ctx.Record.Variant = $"{(create ? (present ? "replace" : "create") : "drop")} {kind}";
        ctx.Write(slot, new DdlValue(create, ctx.Id));

        string sql = (kind, create) switch
        {
            ("seq", true) => $"CREATE SEQUENCE ob_seq_{k} START WITH {ctx.Id * SequenceStride}",
            ("seq", false) => $"DROP SEQUENCE IF EXISTS ob_seq_{k}",
            ("view", true) => $"CREATE OR REPLACE VIEW ob_view_{k} AS SELECT {ctx.Id} AS x",
            ("view", false) => $"DROP VIEW IF EXISTS ob_view_{k}",
            ("fn", true) => $"CREATE OR REPLACE FUNCTION ob_fn_{k}() RETURNS INT64 LANGUAGE csharp AS $$ return {ctx.Id}; $$",
            ("fn", false) => $"DROP FUNCTION IF EXISTS ob_fn_{k}",
            ("trg", true) => $"CREATE TRIGGER ob_trg_{k} ON ob_trg_t_{k} BEFORE INSERT LANGUAGE csharp AS $$ NEW!.tag = {ctx.Id}; $$",
            _ => $"DROP TRIGGER ob_trg_{k} ON ob_trg_t_{k}",
        };
        await ctx.ExecAsync(sql).ConfigureAwait(false);
    }

    public override void OnEnd(DdlTxnRecord record, DdlRegistry registry)
    {
        foreach (DdlWrite write in record.Writes)
            if (!record.Aborted)
                registry.Believe(write.Slot, write.Value.Present);
    }

    public override IEnumerable<DdlProbe> Probes(DdlSpec spec, DdlRegistry registry, bool all)
    {
        foreach (string kind in spec.ObjectKinds)
        {
            for (int k = 0; k < spec.ObjectSlots; k++)
            {
                int slot = k;
                yield return kind switch
                {
                    "seq" => new DdlProbe($"ob:seq:{slot}", "nextval", $"SELECT nextval('ob_seq_{slot}')", false, false, (answer, obs) =>
                    {
                        if (Absent(answer, obs, SequenceMissing))
                            return;
                        obs.Kind = "present";
                        obs.Tag = Long(answer.Rows[0][0]) / SequenceStride;
                    }),
                    "view" => new DdlProbe($"ob:view:{slot}", "select", $"SELECT x FROM ob_view_{slot}", false, false, (answer, obs) =>
                    {
                        if (Absent(answer, obs, TableMissing, ViewMissing))
                            return;
                        obs.Kind = "present";
                        obs.Tag = Long(answer.Rows[0][0]);
                    }),
                    "fn" => new DdlProbe($"ob:fn:{slot}", "call", $"SELECT ob_fn_{slot}()", false, false, (answer, obs) =>
                    {
                        if (!answer.Ok && answer.Code == FunctionNotFound && !answer.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                        {
                            obs.Kind = "error";
                            obs.Code = answer.Code;
                            obs.Detail = answer.Message;
                            return;
                        }

                        if (Absent(answer, obs, FunctionNotFound))
                            return;
                        obs.Kind = "present";
                        obs.Tag = Long(answer.Rows[0][0]);
                    }),
                    _ => new DdlProbe($"ob:trg:{slot}", "insert",
                        $"INSERT INTO ob_trg_t_{slot} (id, tag) VALUES (?, 0) RETURNING tag", true, true, (answer, obs) =>
                        {
                            if (Absent(answer, obs))
                                return;
                            long tag = answer.Rows.Count > 0 ? Long(answer.Rows[0][0]) : 0;
                            obs.Kind = tag == 0 ? "absent" : "present";
                            obs.Tag = tag == 0 ? null : tag;
                        })
                    {
                        // Each run inserts a row of its own: the final read runs one probe on every node, round after round.
                        Fresh = () => $"INSERT INTO ob_trg_t_{slot} (id, tag) VALUES ({registry.NextProbeKey()}, 0) RETURNING tag",
                    },
                };
            }
        }
    }
}
