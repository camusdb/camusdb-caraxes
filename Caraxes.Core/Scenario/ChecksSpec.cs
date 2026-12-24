/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

namespace Caraxes.Core.Scenario;

/// <summary>
/// Per-scenario pass/fail rules layered on top of the always-on checks (workload validity,
/// reconciliation, and — fault-free only — no internal errors). These grade the resilience the fault
/// correlation measures. Every rule has a default, so a scenario that omits the block still gets a
/// sensible resilience bar.
/// </summary>
public sealed class ChecksSpec
{
    /// <summary>Every healed fault must let the workload's error rate return to near-zero within this
    /// many seconds of the heal. The default is generous enough for a Raft re-election plus client
    /// endpoint-pool requarantine, tight enough to catch a cluster that limps for a minute.</summary>
    public double MaxRecoverySeconds { get; set; } = 45;

    /// <summary>Require every healed fault to be observed recovering before the run ends. When false,
    /// a fault whose recovery was not observed (the run ended first) is reported but not failed.</summary>
    public bool RequireRecovery { get; set; } = true;

    /// <summary>
    /// Fail the run on the recovery rules: recovery not observed, recovery over <see cref="MaxRecoverySeconds"/>, and
    /// the three throughput-recovery rules. When false, those findings are still reported, marked <c>NOT GRADED</c>,
    /// but they do not fail the run.
    ///
    /// <para>For a correctness gate on a machine whose speed is not known, such as a CI runner: there, a slow recovery
    /// says more about the machine than about the change, and a red run for that reason hides the red runs that
    /// matter. The total-outage rule (<see cref="RequireProgressUnderFault"/>), node health, Elle, reconciliation and
    /// the divergent-apply check are not affected. <c>caraxes run --correctness-only</c> sets this to false.</para>
    /// </summary>
    public bool GradeRecovery { get; set; } = true;

    /// <summary>The recovery gate on throughput: after each heal, the trailing 5-second mean of
    /// completed operations must regain this share of the pre-fault median (the clean minute before
    /// the injection) within <see cref="MaxRecoverySeconds"/>. The error-rate rule alone passes a
    /// cluster that serves cleanly at a third of its prior rate — the shape of a residual read-only
    /// key wedge, or of a leader waiting beyond quorum on a lagging replica. 0 disables the gate;
    /// the default is the plan's 90%.</summary>
    public double MinRecoveredThroughputFraction { get; set; } = 0.9;

    /// <summary>
    /// The floor on throughput <b>inside</b> a fault window: the mean completed operations per second
    /// over the window must be at least this share of the pre-fault median (the clean minute before
    /// the injection). 0 (the default) turns it off.
    ///
    /// <para>The recovery rules judge the tail after a heal; nothing else judges the window itself,
    /// and for an operation that is not an outage — a backup, a leader transfer — the window is the
    /// whole cost. A backup scenario sets this to say how much a backup may take from the foreground
    /// while it runs. A window whose bar was set on the host device's slow regime is reported as
    /// inadmissible rather than failed, like the held rule. Healed windows only: a fault never healed
    /// (a permanent kill) runs to the end of the series and may cost capacity for the rest of the run.</para>
    /// </summary>
    public double MinThroughputUnderFaultFraction { get; set; }

    /// <summary>The workload must keep completing at least some operations during every fault window
    /// (availability under fault). A window with zero completed ops means a total outage.</summary>
    public bool RequireProgressUnderFault { get; set; } = true;

    /// <summary>Every node must keep answering <c>/ping</c> throughout the measured window, except
    /// while a fault targeting it (or the whole cluster) is active plus recovery grace. Container
    /// state is deliberately not consulted: a node process has aborted while its container stayed
    /// <c>Up</c>, and that run must FAIL, not pass on green docker state.</summary>
    public bool RequireNodeHealth { get; set; } = true;

    /// <summary>
    /// Fail the run when any node logged a same-revision divergent apply: two committed log entries wrote different
    /// values to one key at one revision, so the second replaced the first and an acknowledged write is gone.
    ///
    /// <para>Default true, for every workload: it is a correctness signal, like reconciliation, and it needs no workload
    /// model to be read. It depends on captured node logs; with <c>capture_node_logs: false</c> the check cannot run and
    /// says so. Turn it off only for a run that expects the line, such as a reproduction of the defect itself.</para>
    /// </summary>
    public bool RequireNoDivergentApply { get; set; } = true;

    /// <summary>
    /// Fail the run when the node logs show a commit that used a stale base: a late stale-base veto that two or more
    /// nodes report for one transaction and key (an acknowledged write is lost), or a one-phase commit that exactly one
    /// node rejected at its apply (that node left the state of its peers). See <c>StaleBaseCommitCheck</c>.
    ///
    /// <para>Default true, for every workload, like <see cref="RequireNoDivergentApply"/>. A late veto that one node
    /// reports alone is not graded: a node that replays its backlog after a restart reports it for commits its peers
    /// took in order. The check depends on captured node logs and says so when there are none.</para>
    /// </summary>
    public bool RequireNoStaleBaseCommit { get; set; } = true;

    /// <summary>
    /// Fail the run when the load generator's own resource check flagged it — CPU-bound, pausing for
    /// GC, backed up in its thread pool, or pinned at its in-flight cap.
    ///
    /// <para>Default false, because a reliability scenario asks whether the cluster stayed correct
    /// under fault, and a generator working hard does not invalidate that answer. Turn it on for a
    /// <b>capacity</b> scenario, where the whole claim is that the number measured is the cluster's:
    /// there, a flagged generator means the run measured itself.</para>
    /// </summary>
    public bool RequireClientHeadroom { get; set; }

    /// <summary>
    /// Fail the run when every node reported ready and every fact was captured is not true — that is,
    /// when a node could not be asked what it was running, or answered that it was not ready.
    ///
    /// <para>Default false so a scenario on an older node image, whose <c>/v1/version</c> does not
    /// exist yet, still runs. Turn it on for a run whose result has to be reproducible later, where a
    /// missing build fingerprint means the number can never be compared against anything.</para>
    /// </summary>
    public bool RequireClusterFacts { get; set; }

    /// <summary>
    /// Fail the run when the host was already busy with unrelated work before it started.
    ///
    /// <para>Default false: a reliability scenario still answers its question on a loaded machine.
    /// Turn it on for a <b>capacity</b> run, where the number is meaningless if something else was
    /// taking cores. A six-run A/B was measured on a contended box and had to be discarded — its
    /// control arm read 13% below two earlier measurements of the same configuration, and nothing in
    /// the harness noticed.</para>
    /// </summary>
    public bool RequireQuietHost { get; set; }

    /// <summary>
    /// Fail the run when leadership was still concentrated on one node as the measured window opened.
    ///
    /// <para>Default false: a reliability scenario answers its question on a lopsided cluster, and a
    /// few scenarios concentrate leadership on purpose. Turn it on for a <b>capacity</b> run, where
    /// the claim is that the number measured is the cluster's.</para>
    ///
    /// <para>It is not a redundant check on the request distribution, which is the trap it exists to
    /// close: a measured run split requests 33.4/33.3/33.4 across three gateways — reported as
    /// "Distributed" — while one node led every partition and carried 100% of the Raft and durable
    /// write work. An even gateway share says nothing about which disk does the writing.</para>
    /// </summary>
    public bool RequireSpreadLeadership { get; set; }

    /// <summary>
    /// Fail the run as vacuous when no key range of the workload's tables split while the workload ran: no
    /// range boundary of one of those tables, or of one of their indexes, appeared after the first sample.
    ///
    /// <para>Default false. Turn it on for a scenario whose claim is "correct while ranges split". Split
    /// settings that miss a precondition do not stop a node from starting, so a misconfigured split run
    /// looks the same as a working one, and its pass then says nothing about splits. Splits during the
    /// seeding <c>init</c> do not count: the poller starts with the measured invocation.</para>
    ///
    /// <para>A split of another table does not count either. The seeded accounts table splits a few seconds
    /// after the seeding, so on some nights it split after the workload started, and <c>append-split</c>
    /// passed three times with no split of the table that its history describes.</para>
    /// </summary>
    public bool RequireSplit { get; set; }

    /// <summary>
    /// The tables whose splits satisfy <see cref="RequireSplit"/>, in the workload's database. Empty (the
    /// default) is <see cref="WorkloadSpec.OperationTables"/>, the tables that the workload kind works on.
    /// Name them when something other than the workload makes the table that splits.
    /// </summary>
    public List<string> SplitTables { get; set; } = [];

    /// <summary>
    /// Fail the run as vacuous when no replica set changed while the workload ran: no partition's
    /// placement generation rose between two samples.
    ///
    /// <para>Default false. Turn it on for a scenario whose claim is "correct while replicas move". With
    /// as many nodes as the replication factor, every node hosts every range and the planner has nothing
    /// to move, so such a run passes without having moved a replica.</para>
    /// </summary>
    public bool RequireReplicaMove { get; set; }

    /// <summary>
    /// Fail an Elle run as vacuous when fewer than this many transactions committed (the history's
    /// <c>:ok</c> count). 0 (the default) turns it off.
    ///
    /// <para>A correctness run has no throughput rule, so a cluster that is wedged for the whole window
    /// passes with three completed operations and a valid history of nothing: two such nights were
    /// recorded as green. A volume arm sets this to the count it claims, a million, and
    /// <see cref="WorkloadSpec.StopAfterCompleted"/> to the same number, so the run ends when it has the
    /// count and fails when the duration ran out first.</para>
    /// </summary>
    public long MinCommittedTxns { get; set; }

    /// <summary>An independent copy, field for field. Memberwise for the reason given on
    /// <see cref="WorkloadSpec.Clone"/>: a hand-written list silently drops the next field added.</summary>
    public ChecksSpec Clone()
    {
        ChecksSpec copy = (ChecksSpec)MemberwiseClone();
        copy.SplitTables = [.. SplitTables];
        return copy;
    }

    public void Validate()
    {
        if (SplitTables.Count > 0 && !RequireSplit)
            throw new ScenarioException("'checks.split_tables' names the tables that 'checks.require_split' watches, but require_split is off");
        if (SplitTables.Any(string.IsNullOrWhiteSpace))
            throw new ScenarioException("'checks.split_tables' has an empty table name");
        if (MinCommittedTxns < 0)
            throw new ScenarioException($"'checks.min_committed_txns' must be >= 0 (0 = off), got {MinCommittedTxns}");
        if (MaxRecoverySeconds <= 0)
            throw new ScenarioException($"'checks.max_recovery_seconds' must be > 0, got {MaxRecoverySeconds}");
        if (MinRecoveredThroughputFraction is < 0 or > 1)
            throw new ScenarioException(
                $"'checks.min_recovered_throughput_fraction' must be between 0 (off) and 1, got {MinRecoveredThroughputFraction}");
        if (MinThroughputUnderFaultFraction is < 0 or > 1)
            throw new ScenarioException(
                $"'checks.min_throughput_under_fault_fraction' must be between 0 (off) and 1, got {MinThroughputUnderFaultFraction}");
    }
}
