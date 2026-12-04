/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Nemesis;

namespace Caraxes.Core.Ddl;

/// <summary>
/// The <c>ddl:</c> block of a scenario: a transactional-DDL workload that runs host-side beside the scenario's workload.
/// Migrators run schema changes in explicit transactions, observers read what every node shows while they run, writers
/// probe the constraints that a transaction stages on a shared table, and an autocommit client takes the shared DDL lock
/// path. Everything goes to one history, which <see cref="DdlChecker"/> holds to the transactional DDL contract of
/// CamusDB (docs/transactions-locking-and-isolation.md §9.7, docs/distributed-schema-architecture.md §9.2).
/// </summary>
public sealed class DdlSpec
{
    /// <summary>Every template the driver knows, in the order docs/ddl.md lists them.</summary>
    public static readonly IReadOnlyList<string> TemplateNames =
    [
        "chain_view", "chain_cols", "chain_view_unlocked", "swap", "rename", "create_fill", "drop_rollback",
        "shared_index", "shared_constraint", "objects",
    ];

    /// <summary>The object kinds of the <c>objects</c> template.</summary>
    public static readonly IReadOnlyList<string> ObjectKindNames = ["seq", "view", "fn", "trg"];

    /// <summary>The finding classes that <see cref="FailOn"/> may promote to failures.</summary>
    public static readonly IReadOnlyList<string> FindingClasses =
        ["non-monotonic-unfenced", "view-pin", "unexpected-refusal", "autocommit"];

    /// <summary>The database the driver works in. Empty uses the workload's.</summary>
    public string Database { get; set; } = "";

    /// <summary>When the migrators start, from the start of the workload run. Empty uses the workload's warm-up. The
    /// driver creates its objects before that, during the warm-up.</summary>
    public string StartAfter { get; set; } = "";

    /// <summary>How long the migrators run. Empty uses the workload's duration.</summary>
    public string RunFor { get; set; } = "";

    public int Migrators { get; set; } = 6;

    public int ObserversPerNode { get; set; } = 2;

    public int ObserverPauseMs { get; set; } = 5;

    /// <summary>Clients that write rows a staged constraint must refuse (<c>shared_constraint</c>). 0 disables them.</summary>
    public int Writers { get; set; } = 2;

    public int WriterPauseMs { get; set; } = 20;

    /// <summary>Clients that run autocommit DDL, the path that shares the DDL lock. 0 disables them.</summary>
    public int Autocommit { get; set; } = 1;

    public int AutocommitPauseMs { get; set; } = 500;

    /// <summary>Rows of the table the autocommit client builds an index on, so the build takes a while.</summary>
    public int AutocommitBigRows { get; set; } = 5000;

    /// <summary>Share of migrations that end in ROLLBACK instead of COMMIT.</summary>
    public int RollbackPercent { get; set; } = 15;

    /// <summary>Share of migrations whose client walks away after the body, sending neither COMMIT nor ROLLBACK. The
    /// transaction keeps the DDL lock until the server or a <c>kill-ddl-txn</c> fault ends it.</summary>
    public int AbandonPercent { get; set; }

    public int StatementTimeoutSeconds { get; set; } = 60;

    public int ProbeTimeoutSeconds { get; set; } = 60;

    /// <summary>How many times a migration refused with a retryable code is run again from BEGIN (each run is a
    /// migration of its own, with its own id).</summary>
    public int Retries { get; set; } = 5;

    /// <summary>Weight of each template. A template left out does not run.</summary>
    public Dictionary<string, int> Templates { get; set; } = new()
    {
        ["chain_view"] = 25, ["chain_cols"] = 10, ["swap"] = 15, ["rename"] = 10, ["create_fill"] = 15,
        ["drop_rollback"] = 10, ["shared_index"] = 5, ["shared_constraint"] = 5, ["objects"] = 5,
    };

    public int ChainLanes { get; set; } = 2;

    /// <summary>Entries of one chain before the next migration of its lane starts a new one.</summary>
    public int ChainLength { get; set; } = 40;

    public int SwapSlots { get; set; } = 2;

    public int RenameSlots { get; set; } = 2;

    public int KeepSlots { get; set; } = 2;

    public int KeepRows { get; set; } = 200;

    public int FillRows { get; set; } = 40;

    /// <summary>Tables of <c>create_fill</c> the driver keeps before a migration drops the oldest.</summary>
    public int FillCap { get; set; } = 12;

    public int SharedIndexSlots { get; set; } = 2;

    /// <summary>The table the workload writes, on which <c>shared_index</c> runs its online builds.</summary>
    public string SharedTable { get; set; } = "workload_accounts";

    public string SharedColumn { get; set; } = "balance";

    public int ObjectSlots { get; set; } = 2;

    /// <summary>Kinds of the <c>objects</c> template: <c>seq</c>, <c>view</c>, <c>fn</c> (needs
    /// <c>inline_functions_enabled</c>) and <c>trg</c> (needs <c>inline_triggers_enabled</c>).</summary>
    public List<string> ObjectKinds { get; set; } = ["seq", "view"];

    /// <summary>Kinds of the <c>shared_constraint</c> template: <c>ck</c> (CHECK), <c>nn</c> (NOT NULL) and <c>fk</c>
    /// (FOREIGN KEY). Each migration picks one at random.</summary>
    public List<string> ConstraintKinds { get; set; } = ["ck", "nn", "fk"];

    /// <summary>How long a <c>shared_constraint</c> migration keeps its transaction open after its staged constraint
    /// answered, before its next statement: the window a <c>pause-ddl-stager</c> fault freezes it in. 0 goes on at
    /// once.</summary>
    public int StageHoldMs { get; set; }

    /// <summary>Times at which the driver turns <c>transactional_ddl_enabled</c> off and on again around a transaction
    /// that straddles the change.</summary>
    public List<DdlFlipSpec> SettingFlips { get; set; } = [];

    /// <summary>How often the driver forks a branch database while migrations commit. <c>0s</c> never does.</summary>
    public string BranchEvery { get; set; } = "0s";

    public int ConvergeTimeoutSeconds { get; set; } = 180;

    /// <summary>How long the end state must hold on every node before it is judged.</summary>
    public int StableSeconds { get; set; } = 6;

    public DdlRequireSpec Require { get; set; } = new();

    /// <summary>Finding classes that fail the run. A finding is reported in every case.</summary>
    public List<string> FailOn { get; set; } = [];

    /// <summary>Fails the run when no DDL transaction committed for longer than this while the migrators ran. 0 only
    /// reports the longest stall.</summary>
    public int MaxStallSeconds { get; set; }

    public void Validate()
    {
        void Positive(int value, string key, int min = 0)
        {
            if (value < min)
                throw new DdlSpecException($"'ddl.{key}' must be >= {min}, got {value}");
        }

        Positive(Migrators, "migrators", 1);
        Positive(ObserversPerNode, "observers_per_node");
        Positive(ObserverPauseMs, "observer_pause_ms");
        Positive(Writers, "writers");
        Positive(WriterPauseMs, "writer_pause_ms");
        Positive(Autocommit, "autocommit");
        Positive(AutocommitPauseMs, "autocommit_pause_ms");
        Positive(AutocommitBigRows, "autocommit_big_rows", 1);
        Positive(StatementTimeoutSeconds, "statement_timeout_seconds", 1);
        Positive(ProbeTimeoutSeconds, "probe_timeout_seconds", 1);
        Positive(Retries, "retries");
        Positive(ChainLanes, "chain_lanes", 1);
        Positive(ChainLength, "chain_length", 2);
        Positive(SwapSlots, "swap_slots", 1);
        Positive(RenameSlots, "rename_slots", 1);
        Positive(KeepSlots, "keep_slots", 1);
        Positive(KeepRows, "keep_rows", 1);
        Positive(FillRows, "fill_rows", 1);
        Positive(FillCap, "fill_cap", 1);
        Positive(SharedIndexSlots, "shared_index_slots", 1);
        Positive(ObjectSlots, "object_slots", 1);
        Positive(ConvergeTimeoutSeconds, "converge_timeout_seconds", 1);
        Positive(StableSeconds, "stable_seconds");
        Positive(MaxStallSeconds, "max_stall_seconds");

        if (RollbackPercent is < 0 or > 100)
            throw new DdlSpecException($"'ddl.rollback_percent' must be 0-100, got {RollbackPercent}");
        if (AbandonPercent is < 0 or > 100 || RollbackPercent + AbandonPercent > 100)
            throw new DdlSpecException($"'ddl.abandon_percent' must be 0-100 and leave room for commits, got {AbandonPercent}");

        foreach ((string name, int weight) in Templates)
        {
            if (!TemplateNames.Contains(name))
                throw new DdlSpecException($"unknown ddl template '{name}'; known templates: {string.Join(", ", TemplateNames)}");
            if (weight < 0)
                throw new DdlSpecException($"'ddl.templates.{name}' must be >= 0, got {weight}");
        }

        if (Templates.Values.Sum() == 0)
            throw new DdlSpecException("'ddl.templates' gives every template weight 0; give one of them some weight");

        foreach (string kind in ObjectKinds)
            if (!ObjectKindNames.Contains(kind))
                throw new DdlSpecException($"unknown ddl object kind '{kind}'; known kinds: {string.Join(", ", ObjectKindNames)}");
        if (Weight("objects") > 0 && ObjectKinds.Count == 0)
            throw new DdlSpecException("'ddl.object_kinds' is empty but the objects template has weight");

        foreach (string kind in ConstraintKinds)
            if (!SharedConstraintTemplate.Kinds.Contains(kind))
                throw new DdlSpecException($"unknown ddl constraint kind '{kind}'; known kinds: {string.Join(", ", SharedConstraintTemplate.Kinds)}");
        if (Weight("shared_constraint") > 0 && ConstraintKinds.Count == 0)
            throw new DdlSpecException("'ddl.constraint_kinds' is empty but the shared_constraint template has weight");

        if (StageHoldMs < 0)
            throw new DdlSpecException($"'ddl.stage_hold_ms' must be >= 0, got {StageHoldMs}");

        if (string.IsNullOrWhiteSpace(SharedTable) || string.IsNullOrWhiteSpace(SharedColumn))
            throw new DdlSpecException("'ddl.shared_table' and 'ddl.shared_column' must name the workload's table and a column of it");

        foreach (string cls in FailOn)
            if (!FindingClasses.Contains(cls))
                throw new DdlSpecException($"unknown ddl finding class '{cls}' in 'ddl.fail_on'; known classes: {string.Join(", ", FindingClasses)}");

        Parse(StartAfter, "start_after", allowEmpty: true);
        Parse(RunFor, "run_for", allowEmpty: true);
        Parse(BranchEvery, "branch_every", allowEmpty: false);

        foreach (DdlFlipSpec flip in SettingFlips)
        {
            Parse(flip.At, "setting_flips.at", allowEmpty: false);
            Parse(flip.Hold, "setting_flips.hold", allowEmpty: false);
            if (flip.Outcome is not ("commit" or "rollback"))
                throw new DdlSpecException($"'ddl.setting_flips.outcome' must be commit or rollback, got '{flip.Outcome}'");
        }

        Require.Validate();
    }

    private static TimeSpan? Parse(string value, string key, bool allowEmpty)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (allowEmpty)
                return null;
            throw new DdlSpecException($"'ddl.{key}' is empty");
        }

        try
        {
            return DurationParser.Parse(value);
        }
        catch (FormatException e)
        {
            throw new DdlSpecException($"'ddl.{key}': {e.Message}");
        }
    }

    public int Weight(string template) => Templates.TryGetValue(template, out int weight) ? weight : 0;

    public bool Uses(string template) => Weight(template) > 0;

    public bool FailsOn(string findingClass) => FailOn.Contains(findingClass);

    public TimeSpan EffectiveStartAfter(string workloadWarmup) =>
        Parse(StartAfter, "start_after", allowEmpty: true) ?? DurationParser.Parse(workloadWarmup);

    public TimeSpan EffectiveRunFor(string workloadDuration) =>
        Parse(RunFor, "run_for", allowEmpty: true) ?? DurationParser.Parse(workloadDuration);

    public TimeSpan EffectiveBranchEvery => DurationParser.Parse(BranchEvery);

    public string EffectiveDatabase(string workloadDatabase) => string.IsNullOrWhiteSpace(Database) ? workloadDatabase : Database;
}

/// <summary>One turn of <c>transactional_ddl_enabled</c> off and on again (see <see cref="DdlDriver"/>).</summary>
public sealed class DdlFlipSpec
{
    public string At { get; set; } = "60s";

    /// <summary>How long the setting stays off.</summary>
    public string Hold { get; set; } = "10s";

    /// <summary>How the transaction that straddles the change ends: <c>commit</c> or <c>rollback</c>.</summary>
    public string Outcome { get; set; } = "commit";
}

/// <summary>What a run must have done for its verdict to mean anything; a run below a bound fails as VACUOUS.</summary>
public sealed class DdlRequireSpec
{
    /// <summary>Committed migrations of each template with weight.</summary>
    public int CommitsPerTemplate { get; set; } = 3;

    /// <summary>Migrations refused because the schema moved under them (<c>CADB0502</c>).</summary>
    public int BaseMoved { get; set; }

    /// <summary>Observations made while a migration of their slot was committing (between COMMIT sent and answered).</summary>
    public int InWindowObservations { get; set; } = 10;

    /// <summary>COMMITs that no node answered.</summary>
    public int UnknownCommits { get; set; }

    /// <summary>Node log lines of the resolver ending a change set that its transaction left pending.</summary>
    public int ResolverLines { get; set; }

    /// <summary><c>kill-ddl-txn</c> faults that killed a transaction holding the DDL lock.</summary>
    public int Kills { get; set; }

    public void Validate()
    {
        foreach ((string key, int value) in new[]
                 {
                     ("commits_per_template", CommitsPerTemplate), ("base_moved", BaseMoved),
                     ("in_window_observations", InWindowObservations), ("unknown_commits", UnknownCommits),
                     ("resolver_lines", ResolverLines), ("kills", Kills),
                 })
            if (value < 0)
                throw new DdlSpecException($"'ddl.require.{key}' must be >= 0, got {value}");
    }
}

public sealed class DdlSpecException : Exception
{
    public DdlSpecException(string message) : base(message)
    {
    }
}
