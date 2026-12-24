/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

namespace Caraxes.Core.Nemesis;

/// <summary>
/// The fault schedule for a scenario. Either an explicit <see cref="Events"/> timeline (each event
/// timed from the start of the workload run) or a seeded <see cref="Random"/> soak that keeps
/// injecting until the workload finishes — not both.
/// </summary>
public sealed class NemesisSpec
{
    /// <summary>Seed for target selection and the random schedule, so a nemesis run is reproducible.</summary>
    public int Seed { get; set; } = 1;

    public List<NemesisEvent> Events { get; set; } = [];

    public RandomNemesisSpec? Random { get; set; }

    public void Validate()
    {
        if (Events.Count > 0 && Random is not null)
            throw new NemesisException("nemesis has both 'events' and 'random'; use one or the other");

        if (Events.Count == 0 && Random is null)
            throw new NemesisException("nemesis has neither 'events' nor 'random'; give it something to do");

        foreach (NemesisEvent e in Events)
            e.Validate();

        if (Events.Where(e => e.Fault == "migrate").GroupBy(e => e.Migration).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new NemesisException($"nemesis event 'migrate': migration {twice.Key} is scheduled more than once");

        Random?.Validate();
    }

    /// <summary>Whether any event, or the random soak, can inject a fault of this kind.</summary>
    public bool Uses(string kind)
        => Events.Any(e => e.Fault == kind) || (Random?.Faults.Contains(kind) ?? false);
}

/// <summary>
/// One scheduled fault: what, to whom, when, and for how long. <see cref="At"/> and
/// <see cref="Duration"/> are compact duration strings (<c>20s</c>, <c>1m</c>). A non-healable fault
/// (crash, remove-node) ignores duration.
/// </summary>
public sealed class NemesisEvent
{
    /// <summary>Fault kind: kill | stop | pause | partition | slow | loss | fill-disk | slow-disk | disk-corrupt | remove-node |
    /// leader-transfer | clock-skew | backup | add-node | sql | migrate | split | kill-ddl-txn | pause-ddl-stager | edition-phase.</summary>
    public string Fault { get; set; } = "";

    /// <summary>Target: a node name (camusN) or <c>random</c>.</summary>
    public string Target { get; set; } = "random";

    /// <summary>Offset from the start of the workload run at which the fault is injected.</summary>
    public string At { get; set; } = "0s";

    /// <summary>How long the fault is held before healing. Ignored for non-healable faults.</summary>
    public string Duration { get; set; } = "10s";

    /// <summary>Override healing: <c>false</c> turns a kill into crash-then-repair (never restarted)
    /// or holds a partition open for the rest of the run. Null keeps the fault's own default.</summary>
    public bool? Heal { get; set; }

    /// <summary>Added latency in ms for the <c>slow</c> fault.</summary>
    public int DelayMs { get; set; } = 100;

    /// <summary>Packet loss percentage for the <c>loss</c> fault.</summary>
    public double LossPercent { get; set; } = 10;

    /// <summary>Write cap in bytes per second for the <c>slow-disk</c> fault (0 = no byte cap). The
    /// default, 4 KiB/s, is a device pause: one 4 KiB fsync per second, so a node writing tens of KiB
    /// per operation stalls for the whole hold. Set it to a few MiB/s for a merely slow disk.</summary>
    public long WriteBps { get; set; } = 4096;

    /// <summary>Write cap in I/O operations per second for the <c>slow-disk</c> fault (0 = none).</summary>
    public long WriteIops { get; set; }

    /// <summary>Read cap in bytes per second for the <c>slow-disk</c> fault (0 = none). A pausing device
    /// stalls reads too; leave it 0 to pause writes only.</summary>
    public long ReadBps { get; set; }

    /// <summary>Whole-disk <c>MAJ:MIN</c> for the <c>slow-disk</c> fault, when the host's docker data
    /// root cannot be resolved automatically. Null (the default) derives it from /proc and /sys.</summary>
    public string? Device { get; set; }

    /// <summary>Destination node for the <c>leader-transfer</c> fault (a node name). Null hands each
    /// partition to its first other voter. The target of the event is the node that gives leadership
    /// up — <c>leader</c> for whoever leads at that moment.</summary>
    public string? To { get; set; }

    /// <summary>Wall-clock offset in milliseconds for the <c>clock-skew</c> fault: positive moves the
    /// node's clock forward, negative moves it back. The default, +10 s, is above the 5 s lead at which
    /// a snapshot read skips the serving node's clock fence.</summary>
    public long OffsetMs { get; set; } = 10_000;

    /// <summary>The largest <see cref="OffsetMs"/> in either direction. The development certificate is
    /// valid from one day before it was made, so a node set further back than that rejects its peers'
    /// certificates as not yet valid; half a day keeps a margin and still reaches every wall-clock
    /// lease and retention window a scenario would target.</summary>
    public const long MaxOffsetMs = 12 * 60 * 60 * 1000L;

    /// <summary>What the <c>backup</c> fault takes: <c>incremental</c> (the default; chains on the target
    /// node's newest backup, and starts the chain with a full when there is none), <c>full</c>, or
    /// <c>coordinated</c> (the cluster-wide consistent cut, accepted only by the meta-partition leader;
    /// the fault retries on the other nodes when the target is not it).</summary>
    public string BackupKind { get; set; } = "incremental";

    /// <summary>Name of the node the <c>add-node</c> fault boots (<c>camusN</c>, beyond the fleet). Empty
    /// takes the next free index. The slot must be within the certificate's spare SANs.</summary>
    public string NodeName { get; set; } = "";

    /// <summary>Whether the <c>add-node</c> fault seeds the joiner from the target's backup chain (a
    /// closing incremental, a restore on the target, a copy into the joiner's data root) or lets it
    /// start empty. Default true.</summary>
    public bool SeedFromBackup { get; set; } = true;

    /// <summary>What the <c>disk-corrupt</c> fault does to the file: one of <see cref="StorageDamage.Kinds"/>.
    /// Required for that fault, refused for every other kind.</summary>
    public string? Damage { get; set; }

    /// <summary>Which of the node's engines the <c>disk-corrupt</c> fault damages: <c>store</c> (the key-value
    /// store) or <c>wal</c> (the Raft log). Default <c>store</c>.</summary>
    public string DamageLayer { get; set; } = StorageDamage.LayerStore;

    /// <summary>Which file of that engine: <c>sst</c> (the largest), <c>live-log</c>, <c>closed-log</c> or
    /// <c>manifest</c>. Default <c>sst</c>.</summary>
    public string DamageFile { get; set; } = StorageDamage.FileSst;

    /// <summary>Seed of the damage, so a cell reproduces exactly. Default 1.</summary>
    public int DamageSeed { get; set; } = 1;

    /// <summary>Bits for <c>bit-flip</c>, chunks for <c>chunk-shuffle</c>; other damages ignore it. Default 2,
    /// the smallest count a shuffle can use.</summary>
    public int DamageCount { get; set; } = 2;

    /// <summary>The statement the <c>sql</c> fault runs on the target node: DDL (an online schema change)
    /// or a bulk write. Required for <c>sql</c>, refused for every other kind.</summary>
    public string? Sql { get; set; }

    /// <summary>What the <c>sql</c> statement must do: <c>ok</c> (the default), <c>error</c> (it must be
    /// refused, e.g. a delete a foreign key forbids), or <c>any</c> (a fault scheduled into its window
    /// may cut it; <c>schema_verify</c> then judges what it left).</summary>
    public string Expect { get; set; } = "ok";

    /// <summary>Bound on one <c>sql</c> statement, from the host. A schema change waits for its whole
    /// backfill, so this must cover the backfill of the largest table. Default 1800.</summary>
    public int SqlTimeoutSeconds { get; set; } = 1800;

    /// <summary>How many times the <c>sql</c> fault resends a statement refused with a retryable code
    /// (<c>CADB0502</c>, <c>CADB0504</c>). Default 10; 0 tests the first attempt alone.</summary>
    public int SqlRetries { get; set; } = 10;

    /// <summary>The number of the migration that the <c>migrate</c> fault runs, unique in the scenario. Required for
    /// that fault, refused for every other kind.</summary>
    public int Migration { get; set; }

    /// <summary>Whether the <c>migrate</c> fault rolls its transaction back instead of committing it.</summary>
    public bool Rollback { get; set; }

    /// <summary>How long the <c>kill-ddl-txn</c> fault looks for a transaction that holds the DDL lock, and the
    /// <c>pause-ddl-stager</c> fault for a migration with a staged constraint, and the <c>edition-phase</c> fault for a
    /// migration in its phase, before it gives up. Default 20; refused for every other kind.</summary>
    public int? KillWaitSeconds { get; set; }

    /// <summary>The phase that the <c>edition-phase</c> fault waits for: <c>fill</c>, <c>commit</c>, <c>active</c>,
    /// <c>complete</c> or <c>rollback</c>. Required for that fault, refused for every other kind.</summary>
    public string? Phase { get; set; }

    /// <summary>What the <c>edition-phase</c> fault does: <c>kill</c> (the default), <c>pause</c> or <c>partition</c>.</summary>
    public string Action { get; set; } = "kill";

    /// <summary>Which node the <c>edition-phase</c> fault hits: <c>runner</c> (the default), the node that runs the
    /// statement of the phase, or <c>other</c>.</summary>
    public string Victim { get; set; } = "runner";

    /// <summary>The table whose key space the <c>split</c> fault divides, in the workload's database. Default
    /// <c>workload_accounts</c>, the bank table.</summary>
    public string SplitTable { get; set; } = "workload_accounts";

    /// <summary>Which key space of that table the <c>split</c> fault divides: null (the default) for the row
    /// space, or the name of a readable index (<c>primary</c> and <c>&lt;table&gt;_pkey</c> name the primary index).</summary>
    public string? SplitIndex { get; set; }

    /// <summary>Bound on one <c>split</c> event, from the host: the asks stop when it runs out. A split under
    /// write load is refused while a transaction holds a write in the moving range, so the fault keeps asking;
    /// the default, 60 s, is twice the quiesce a move may hold. Keep it inside the window the split must land in.</summary>
    public int SplitTimeoutSeconds { get; set; } = 60;

    /// <summary>How many asks the <c>split</c> fault makes before it gives up, across the nodes it tries.
    /// Default 60, half a second apart.</summary>
    public int SplitRetries { get; set; } = 60;

    /// <summary>Whether the run fails when this <c>split</c> did not commit. Default true: a scenario that puts
    /// a cutover inside another fault's window claims that cutover. False is for a scenario that claims only
    /// that its table split while faults landed, which <c>checks.require_split</c> grades. Under pessimistic
    /// writers one key space can refuse the quiesce for the whole bound, and that is not a fault of the run.</summary>
    public bool SplitRequired { get; set; } = true;

    /// <summary>The index of a <c>camusN</c> name, or null when the name is not of that form.</summary>
    public static int? ParseNodeIndex(string name)
    {
        System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(name.Trim(), "^camus([1-9][0-9]*)$");
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Fault))
            throw new NemesisException("a nemesis event is missing 'fault'");

        FaultFactory.EnsureKnownKind(Fault);

        if (To is not null && Fault != "leader-transfer")
            throw new NemesisException($"nemesis event '{Fault}': 'to' is only meaningful for leader-transfer");

        if (Fault == "sql" && string.IsNullOrWhiteSpace(Sql))
            throw new NemesisException("nemesis event 'sql': give the statement to run in 'sql'");

        if (Fault != "sql" && Sql is not null)
            throw new NemesisException($"nemesis event '{Fault}': 'sql' is only meaningful for the sql fault");

        if (Fault == "migrate" && Migration < 1)
            throw new NemesisException("nemesis event 'migrate': give the migration a number >= 1 in 'migration'");

        if (Fault != "migrate" && (Migration != 0 || Rollback))
            throw new NemesisException($"nemesis event '{Fault}': 'migration' and 'rollback' are only meaningful for the migrate fault");

        if (KillWaitSeconds is not null && Fault is not ("kill-ddl-txn" or "pause-ddl-stager" or "edition-phase"))
            throw new NemesisException($"nemesis event '{Fault}': 'kill_wait_seconds' is only meaningful for the kill-ddl-txn, pause-ddl-stager and edition-phase faults");

        if (Fault != "edition-phase" && Phase is not null)
            throw new NemesisException($"nemesis event '{Fault}': 'phase' is only meaningful for the edition-phase fault");

        if (Fault == "edition-phase")
            foreach ((string key, string? value, IReadOnlyList<string> known) in new[]
                     {
                         ("phase", Phase, Caraxes.Core.Editions.EditionPhaseGate.Phases), ("action", Action, EditionPhaseFault.Actions),
                         ("victim", Victim, EditionPhaseFault.Victims),
                     })
                if (value is null || !known.Contains(value))
                    throw new NemesisException($"nemesis event 'edition-phase': {key} must be one of {string.Join(", ", known)}, got '{value}'");

        if (KillWaitSeconds is < 1)
            throw new NemesisException($"nemesis event '{Fault}': kill_wait_seconds must be >= 1, got {KillWaitSeconds}");

        if (!SqlFault.Expectations.Contains(Expect))
            throw new NemesisException(
                $"nemesis event '{Fault}': expect must be one of {string.Join(", ", SqlFault.Expectations)}, got '{Expect}'");

        if (SqlRetries < 0)
            throw new NemesisException($"nemesis event '{Fault}': sql_retries must be >= 0, got {SqlRetries}");

        if (SqlTimeoutSeconds < 1)
            throw new NemesisException($"nemesis event '{Fault}': sql_timeout_seconds must be >= 1, got {SqlTimeoutSeconds}");

        if (NodeName.Length > 0 && Fault != "add-node")
            throw new NemesisException($"nemesis event '{Fault}': 'node_name' is only meaningful for add-node");

        if (Fault == "split")
        {
            if (string.IsNullOrWhiteSpace(SplitTable))
                throw new NemesisException("nemesis event 'split': 'split_table' must name the table whose key space to divide");
            if (SplitTimeoutSeconds < 1)
                throw new NemesisException($"nemesis event 'split': split_timeout_seconds must be >= 1, got {SplitTimeoutSeconds}");
            if (SplitRetries < 0)
                throw new NemesisException($"nemesis event 'split': split_retries must be >= 0, got {SplitRetries}");
        }
        else if (SplitIndex is not null)
        {
            throw new NemesisException($"nemesis event '{Fault}': 'split_index' is only meaningful for the split fault");
        }
        else if (!SplitRequired)
        {
            throw new NemesisException($"nemesis event '{Fault}': 'split_required' is only meaningful for the split fault");
        }

        if (NodeName.Length > 0 && ParseNodeIndex(NodeName) is null)
            throw new NemesisException($"nemesis event 'add-node': node_name must be camusN, got '{NodeName}'");

        if (!BackupFault.Kinds.Contains(BackupKind.ToLowerInvariant()))
            throw new NemesisException(
                $"nemesis event '{Fault}': backup_kind must be one of {string.Join(", ", BackupFault.Kinds)}, got '{BackupKind}'");

        if (Fault == "disk-corrupt")
        {
            if (string.IsNullOrWhiteSpace(Damage))
                throw new NemesisException("nemesis event 'disk-corrupt': 'damage' is required");
            if (!StorageDamage.Kinds.Contains(Damage))
                throw new NemesisException(
                    $"nemesis event 'disk-corrupt': damage must be one of {string.Join(", ", StorageDamage.Kinds)}, got '{Damage}'");
            if (!StorageDamage.Layers.Contains(DamageLayer))
                throw new NemesisException(
                    $"nemesis event 'disk-corrupt': damage_layer must be one of {string.Join(", ", StorageDamage.Layers)}, got '{DamageLayer}'");
            if (!StorageDamage.Files.Contains(DamageFile))
                throw new NemesisException(
                    $"nemesis event 'disk-corrupt': damage_file must be one of {string.Join(", ", StorageDamage.Files)}, got '{DamageFile}'");
            if (DamageCount < 1 || (Damage == StorageDamage.ChunkShuffle && DamageCount < 2))
                throw new NemesisException($"nemesis event 'disk-corrupt': damage_count is too small for {Damage}, got {DamageCount}");
        }
        else if (Damage is not null)
        {
            throw new NemesisException($"nemesis event '{Fault}': 'damage' is only meaningful for the disk-corrupt fault");
        }

        if (Fault == "clock-skew" && (OffsetMs == 0 || Math.Abs(OffsetMs) > MaxOffsetMs))
            throw new NemesisException(
                $"nemesis event 'clock-skew': offset_ms must be non-zero and within ±{MaxOffsetMs} (12 h), got {OffsetMs}");

        if (Fault == "slow-disk")
        {
            if (WriteBps < 0 || WriteIops < 0 || ReadBps < 0)
                throw new NemesisException("nemesis event 'slow-disk': write_bps, write_iops and read_bps must be >= 0");
            if (WriteBps == 0 && WriteIops == 0 && ReadBps == 0)
                throw new NemesisException("nemesis event 'slow-disk': give at least one of write_bps, write_iops, read_bps");
            if (Device is not null && !System.Text.RegularExpressions.Regex.IsMatch(Device.Trim(), "^[0-9]+:[0-9]+$"))
                throw new NemesisException($"nemesis event 'slow-disk': device must be MAJ:MIN, got '{Device}'");
        }

        try
        {
            DurationParser.Parse(At);
            DurationParser.Parse(Duration);
        }
        catch (FormatException e)
        {
            throw new NemesisException($"nemesis event '{Fault}': {e.Message}");
        }
    }
}

/// <summary>A seeded random soak: pick a fault from <see cref="Faults"/> for a random node every
/// <see cref="MinInterval"/>–<see cref="MaxInterval"/>, hold it <see cref="Duration"/>, repeat up to
/// <see cref="Count"/> times (0 = until the workload ends).</summary>
public sealed class RandomNemesisSpec
{
    public List<string> Faults { get; set; } = [];

    public string MinInterval { get; set; } = "10s";

    public string MaxInterval { get; set; } = "20s";

    public string Duration { get; set; } = "10s";

    /// <summary>Maximum number of faults to inject; 0 = keep going until the workload finishes.</summary>
    public int Count { get; set; }

    public void Validate()
    {
        if (Faults.Count == 0)
            throw new NemesisException("nemesis.random.faults is empty");

        foreach (string fault in Faults)
        {
            FaultFactory.EnsureKnownKind(fault);
            if (fault == "sql")
                throw new NemesisException("nemesis.random cannot draw 'sql': a statement has to be written out, so schedule it as an event");
            if (fault == "migrate")
                throw new NemesisException("nemesis.random cannot draw 'migrate': each migration needs a number of its own, so schedule it as an event");
        }

        try
        {
            TimeSpan min = DurationParser.Parse(MinInterval);
            TimeSpan max = DurationParser.Parse(MaxInterval);
            DurationParser.Parse(Duration);
            if (min > max)
                throw new NemesisException(
                    $"nemesis.random.min_interval ({MinInterval}) must be <= max_interval ({MaxInterval})");
        }
        catch (FormatException e)
        {
            throw new NemesisException($"nemesis.random: {e.Message}");
        }
    }
}

/// <summary>An invalid nemesis specification; the message names the problem.</summary>
public sealed class NemesisException : Exception
{
    public NemesisException(string message) : base(message)
    {
    }
}
