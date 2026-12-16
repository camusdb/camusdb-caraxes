/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.RegularExpressions;
using Caraxes.Core.Cluster;
using Caraxes.Core.Nemesis;

namespace Caraxes.Core.Scenario;

/// <summary>
/// A self-contained test scenario: the cluster to stand up and the workload to drive against it.
/// Nemesis fault timelines and pass/fail rules arrive in later phases; a Phase 2 scenario is a
/// fault-free baseline that proves the cluster+workload path end to end.
/// </summary>
public sealed class ScenarioSpec
{
    public string Name { get; set; } = "";

    /// <summary>The cluster definition, embedded so a scenario is one self-contained file.</summary>
    public ClusterSpec Cluster { get; set; } = new();

    public WorkloadSpec Workload { get; set; } = new();

    /// <summary>Optional fault schedule driven concurrently with the workload. Absent = a fault-free
    /// baseline run.</summary>
    public NemesisSpec? Nemesis { get; set; }

    /// <summary>Pass/fail rules for the resilience the fault correlation measures. Defaulted when omitted.</summary>
    public ChecksSpec Checks { get; set; } = new();

    /// <summary>The post-run proof that the backups taken during the run hold the data: close the chain,
    /// restore it, boot the cluster from the restore and read the ledger back. Absent = not verified.</summary>
    public BackupVerifySpec? BackupVerify { get; set; }

    /// <summary>The post-run proof that the schema changes the run made converged on every node and match
    /// the data: indexes against the primary key, added columns, foreign keys. Absent = not verified.</summary>
    public SchemaVerifySpec? SchemaVerify { get; set; }

    /// <summary>The Elle check of an append run's history. Defaulted when omitted; ignored for the
    /// other workload shapes, which write no history.</summary>
    public ElleSpec Elle { get; set; } = new();

    /// <summary>The transactional DDL workload that runs beside the workload, and its checker. Absent = none.</summary>
    public Caraxes.Core.Ddl.DdlSpec? Ddl { get; set; }

    /// <summary>The schema edition migrations that run beside the workload, with their clients. Absent = none.</summary>
    public Caraxes.Core.Editions.EditionsSpec? Editions { get; set; }

    /// <summary>Tear the cluster down after the run. Default true; set false to leave it up for
    /// inspection (the run still completes and artifacts are collected either way).</summary>
    public bool Teardown { get; set; } = true;

    /// <summary>
    /// Seconds to wait, after seeding and before the measured window opens, for every partition to
    /// have a resolvable leader. 0 skips the wait.
    ///
    /// <para>A node answers <c>/v1/cluster/health</c> as ready before leadership has settled, and
    /// seeding itself creates the tables whose ranges then have to be placed. Measuring across that
    /// settlement charges the run for an election it did not cause, which is exactly the kind of
    /// noise that makes two runs of the same configuration disagree. Waiting costs wall-clock outside
    /// the measured window and nothing else.</para>
    ///
    /// <para>The wait is a best effort: if leadership has not settled by the deadline the run
    /// proceeds and says so, because a scenario that never starts reports nothing at all.</para>
    /// </summary>
    public int SettleSeconds { get; set; } = 30;

    /// <summary>
    /// GiB of ballast to write to the device backing the run directory while the workload warms up, so
    /// the measured window opens with the device's write cache already full and every run measures the
    /// same (steady) device regime. 0 (the default) does nothing. See <see cref="Cluster.DevicePreconditioner"/>
    /// for why this exists and what it does to comparability: runs with and without it are not comparable
    /// to each other, and neither is comparable to a tmpfs run.
    /// </summary>
    public int PreconditionDeviceGb { get; set; }

    /// <summary>
    /// Copy every node's container log into the run artifacts before the cluster is torn down.
    /// Default true.
    ///
    /// <para>Defaults on because a container log is destroyed with its container, and the run that
    /// most needs it is the one that already failed. Some diagnostic witnesses are log lines rather
    /// than counters — printed once at a leadership change, never scraped into the metric series —
    /// so a torn-down fleet turns a reproduced failure into an unattributable one. Capture costs a
    /// few seconds and some disk; losing the evidence costs another soak.</para>
    ///
    /// <para>Set false only when the logs are certain to be worthless and disk is tight. Capture is
    /// best effort either way: a failure to read a log is reported as a note and never fails the
    /// run or skips teardown.</para>
    /// </summary>
    public bool CaptureNodeLogs { get; set; } = true;

    /// <summary>
    /// Last N lines captured per node when <see cref="CaptureNodeLogs"/> is on. Default 0 = the
    /// whole log.
    ///
    /// <para>Prefer the whole log. A tail keeps the end of the run, but the lines that explain a
    /// late failure — a promotion fingerprint, a fence decision — are usually printed when the
    /// event happened, which for a ten-minute fault run is nowhere near the end. Bound this only
    /// when disk actually forces it.</para>
    /// </summary>
    public int NodeLogTail { get; set; }

    /// <summary>
    /// Seconds to keep scraping every node's metrics endpoint <b>after the workload has stopped</b>,
    /// so deferred work can be watched draining. 0 (the default) collects nothing and costs nothing.
    ///
    /// <para>The plan requires that deferred settlement "reach a plateau under sustained load, and
    /// drain to an idle bound after the load stops". Without this the second half is unmeasurable
    /// rather than merely unmeasured: in-run metrics are scraped by the workload container, so every
    /// series ends at the exact moment the drain question begins. Set it longer than the engine's
    /// retention horizon — completion receipts are retained for ten minutes, so a window shorter
    /// than that cannot show them being reclaimed.</para>
    ///
    /// <para>Costs wall-clock after the measured window and nothing during it, so it can never
    /// affect the numbers the run reports.</para>
    /// </summary>
    public int DrainObservationSeconds { get; set; }

    /// <summary>Seconds between post-load scrapes. Only meaningful with
    /// <see cref="DrainObservationSeconds"/>; a drain is a slow curve, so this is coarse by default.</summary>
    public int DrainObservationIntervalSeconds { get; set; } = 15;

    private static readonly Regex NamePattern = new("^[a-z0-9][a-z0-9-]*$", RegexOptions.Compiled);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || !NamePattern.IsMatch(Name))
            throw new ScenarioException(
                $"'name' must be a non-empty lowercase [a-z0-9-] identifier, got '{Name}'");

        if (SettleSeconds < 0)
            throw new ScenarioException($"'settle_seconds' must be >= 0, got {SettleSeconds}");

        if (DrainObservationSeconds < 0)
            throw new ScenarioException(
                $"'drain_observation_seconds' must be >= 0, got {DrainObservationSeconds}; use 0 to skip the drain window");

        if (DrainObservationSeconds > 0 && DrainObservationIntervalSeconds < 1)
            throw new ScenarioException(
                $"'drain_observation_interval_seconds' must be >= 1, got {DrainObservationIntervalSeconds}");

        if (NodeLogTail < 0)
            throw new ScenarioException(
                $"'node_log_tail' must be >= 0, got {NodeLogTail}; use 0 to capture the whole log");

        Cluster.Validate();
        Workload.Validate();
        Nemesis?.Validate();
        Checks.Validate();
        Elle.Validate();

        // Cross-block: the shim is loaded when a node starts, so a fault scheduled against a cluster
        // started without it could only fail at inject time, minutes into the run.
        if (Nemesis?.Uses("clock-skew") == true && !Cluster.ClockSkew)
            throw new ScenarioException(
                "the nemesis schedules 'clock-skew' but the cluster does not load the clock skew shim; set 'cluster.clock_skew: true'");

        // Same shape: a backup directory is a node start-up setting, and a node without one answers
        // every backup request with BackupNotConfigured.
        if (Nemesis?.Uses("backup") == true && !Cluster.Backups)
            throw new ScenarioException(
                "the nemesis schedules 'backup' but the cluster has no backup directory; set 'cluster.backups: true'");

        if (Nemesis?.Events.Any(e => e.Fault == "add-node" && e.SeedFromBackup) == true && !Cluster.Backups)
            throw new ScenarioException(
                "the nemesis schedules 'add-node' seeded from a backup but the cluster has no backup directory; set 'cluster.backups: true' or 'seed_from_backup: false'");

        foreach (NemesisEvent e in Nemesis?.Events.Where(e => e.Fault == "add-node" && e.NodeName.Length > 0) ?? [])
        {
            int index = NemesisEvent.ParseNodeIndex(e.NodeName)!.Value;
            if (index <= Cluster.Nodes)
                throw new ScenarioException($"'add-node' node_name '{e.NodeName}' is already part of the fleet of {Cluster.Nodes}");
            if (index > Cluster.Nodes + Cluster.SpareCerts)
                throw new ScenarioException(
                    $"'add-node' node_name '{e.NodeName}' is beyond the fleet plus 'spare_certs' ({Cluster.Nodes} + {Cluster.SpareCerts}); raise spare_certs");
        }

        BackupVerify?.Validate(this);
        SchemaVerify?.Validate();
        ValidateDdl();
        ValidateEditions();

        // Cross-block, so it lives here rather than in WorkloadSpec: the workload names a node and
        // only the cluster block knows how many there are. Caught at read time because the
        // alternative is a container that starts, fails every request against a DNS name that does
        // not resolve, and reports it as the cluster being unreachable.
        if (!string.IsNullOrWhiteSpace(Workload.Gateway) && !Cluster.NodeNames.Contains(Workload.Gateway))
            throw new ScenarioException(
                $"'workload.gateway' must name a node of this cluster ({string.Join(", ", Cluster.NodeNames)}) " +
                $"or be empty to use the whole endpoint pool, got '{Workload.Gateway}'");
    }

    /// <summary>The <c>ddl:</c> block and what it needs of the other blocks: transactional DDL not turned off, the
    /// inline-code settings for functions and triggers, and a workload that creates the table the shared-table index builds
    /// run on.</summary>
    private void ValidateDdl()
    {
        if (Ddl is null)
            return;

        try
        {
            Ddl.Validate();
            Caraxes.Core.Nemesis.DurationParser.Parse(Workload.Warmup);
            Caraxes.Core.Nemesis.DurationParser.Parse(Workload.Duration);
        }
        catch (Exception e) when (e is Caraxes.Core.Ddl.DdlSpecException or FormatException)
        {
            throw new ScenarioException(e.Message);
        }

        if (CamusdbSetting("transactional_ddl_enabled") == "false")
            throw new ScenarioException(
                "the scenario runs a 'ddl:' block but sets 'cluster.camusdb.transactional_ddl_enabled: false'; the block tests transactional DDL");

        if (Ddl.Uses("objects") && Ddl.ObjectKinds.Contains("fn") && CamusdbSetting("inline_functions_enabled") != "true")
            throw new ScenarioException("'ddl.object_kinds' has 'fn', which needs 'cluster.camusdb.inline_functions_enabled: true'");

        if (Ddl.Uses("objects") && Ddl.ObjectKinds.Contains("trg") && CamusdbSetting("inline_triggers_enabled") != "true")
            throw new ScenarioException("'ddl.object_kinds' has 'trg', which needs 'cluster.camusdb.inline_triggers_enabled: true'");

        if (Ddl.Uses("shared_index") && Ddl.SharedTable == "workload_accounts" && Workload.Kind is not ("bank" or "accounts"))
            throw new ScenarioException(
                $"'ddl.templates.shared_index' builds on workload_accounts, which the '{Workload.Kind}' workload does not create; set 'ddl.shared_table' and 'ddl.shared_column'");
    }

    /// <summary>The <c>editions:</c> block and the node settings it needs: transactional DDL, a minimum deadline below the
    /// one it asks for, and a recent-use time below its quiet time.</summary>
    private void ValidateEditions()
    {
        if (Nemesis?.Events.Any(e => e.Fault == "edition-phase") == true && Editions is null)
            throw new ScenarioException("the scenario has an 'edition-phase' fault and no 'editions:' block");
        if (Editions is null)
            return;

        try
        {
            Editions.Validate();
            Caraxes.Core.Nemesis.DurationParser.Parse(Workload.Warmup);
            Caraxes.Core.Nemesis.DurationParser.Parse(Workload.Duration);
        }
        catch (Exception e) when (e is Caraxes.Core.Editions.EditionsSpecException or FormatException)
        {
            throw new ScenarioException(e.Message);
        }

        if (CamusdbSetting("transactional_ddl_enabled") == "false")
            throw new ScenarioException("the 'editions:' block needs 'cluster.camusdb.transactional_ddl_enabled: true'");

        if (Editions.Endings.GetValueOrDefault("deadline") > 0
            && !(long.TryParse(CamusdbSetting("edition_min_deadline_ms"), out long least) && least <= Editions.DeadlineSeconds * 1000L))
            throw new ScenarioException("the 'deadline' ending of 'editions:' needs 'cluster.camusdb.edition_min_deadline_ms' at or below 'editions.deadline_seconds'");

        if (Editions.Endings.GetValueOrDefault("complete_clean") > 0
            && !(long.TryParse(CamusdbSetting("edition_recent_use_ms"), out long recent) && recent < Editions.QuietMs))
            throw new ScenarioException("the 'complete_clean' ending of 'editions:' needs 'cluster.camusdb.edition_recent_use_ms' below 'editions.quiet_ms'");
    }

    private string? CamusdbSetting(string key) =>
        Cluster.Camusdb.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value?.ToString()?.Trim().ToLowerInvariant();

    /// <summary>The workload locking, inheriting the cluster default when the workload left it blank.</summary>
    public string EffectiveLocking => string.IsNullOrEmpty(Workload.Locking) ? Cluster.Locking : Workload.Locking;

    /// <summary>The workload isolation, inheriting the cluster default when the workload left it blank.</summary>
    public string EffectiveIsolation => string.IsNullOrEmpty(Workload.Isolation) ? Cluster.Isolation : Workload.Isolation;
}

/// <summary>An invalid or unreadable scenario; the message names the offending key.</summary>
public sealed class ScenarioException : Exception
{
    public ScenarioException(string message) : base(message)
    {
    }
}
