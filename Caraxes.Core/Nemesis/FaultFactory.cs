/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Cluster;

namespace Caraxes.Core.Nemesis;

/// <summary>Builds an <see cref="IFault"/> from a scenario event's kind and parameters, and is the
/// single source of truth for which kinds exist (so validation and construction never drift).</summary>
public static class FaultFactory
{
    public static readonly IReadOnlyList<string> KnownKinds =
        ["kill", "stop", "pause", "partition", "slow", "loss", "fill-disk", "slow-disk", "remove-node", "leader-transfer", "clock-skew", "backup", "add-node", "sql", "migrate", "disk-corrupt", "split", "kill-ddl-txn", "pause-ddl-stager", "edition-phase"];

    public static void EnsureKnownKind(string kind)
    {
        if (!KnownKinds.Contains(kind))
            throw new NemesisException(
                $"unknown fault '{kind}'; known faults: {string.Join(", ", KnownKinds)}");
    }

    /// <param name="probes">Shared HTTP probes, needed by faults that read the cluster's placement
    /// (leader-transfer). Process and network faults ignore it.</param>
    public static IFault Create(NemesisEvent e, HttpProbes probes) => Create(e, new NemesisContext(probes));

    /// <param name="context">What a fault may need beyond its target: probes, the orchestrator and the
    /// registry of joined nodes (add-node). Process and network faults ignore it.</param>
    public static IFault Create(NemesisEvent e, NemesisContext context) => e.Fault switch
    {
        "kill" => new KillFault(),
        "stop" => new StopFault(),
        "pause" => new PauseFault(),
        "partition" => new PartitionFault(),
        "slow" => new NetemFault(e.DelayMs, lossPercent: 0, kind: "slow"),
        "loss" => new NetemFault(delayMs: 0, e.LossPercent, kind: "loss"),
        "fill-disk" => new FillDiskFault(),
        "slow-disk" => new SlowDiskFault(e.WriteBps, e.WriteIops, e.ReadBps, e.Device),
        "remove-node" => new RemoveNodeFault(),
        "leader-transfer" => new LeaderTransferFault(context.Probes, e.To),
        "clock-skew" => new ClockSkewFault(e.OffsetMs),
        "backup" => new BackupFault(e.BackupKind),
        "add-node" => new AddNodeFault(context, e.NodeName, e.SeedFromBackup),
        "sql" => new SqlFault(context, e.Sql!, e.Expect, TimeSpan.FromSeconds(e.SqlTimeoutSeconds), e.SqlRetries),
        "migrate" => new MigrateFault(context, e.Migration, e.Rollback, TimeSpan.FromSeconds(e.SqlTimeoutSeconds), e.SqlRetries),
        "disk-corrupt" => new DiskCorruptFault(e.Damage!, e.DamageLayer, e.DamageFile, e.DamageSeed, e.DamageCount, context),
        "split" => new SplitFault(context, e.SplitTable, e.SplitIndex, TimeSpan.FromSeconds(e.SplitTimeoutSeconds), e.SplitRetries, e.SplitRequired),
        "kill-ddl-txn" => new KillDdlTxnFault(context, TimeSpan.FromSeconds(e.KillWaitSeconds ?? 20)),
        "pause-ddl-stager" => new PauseDdlStagerFault(context, TimeSpan.FromSeconds(e.KillWaitSeconds ?? 20)),
        "edition-phase" => new EditionPhaseFault(context, e.Phase!, e.Action, e.Victim, TimeSpan.FromSeconds(e.KillWaitSeconds ?? 20), (int)DurationParser.Parse(e.At).TotalMilliseconds),
        _ => throw new NemesisException($"unknown fault '{e.Fault}'"),
    };

    /// <summary>Whether a fault of this kind heals by default. A random schedule uses this to decide
    /// if it should schedule a heal; an explicit event can override via <see cref="NemesisEvent.Heal"/>.</summary>
    public static bool DefaultHealable(string kind) => kind != "remove-node";
}
