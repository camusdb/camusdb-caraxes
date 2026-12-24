/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using Caraxes.Core.Cluster;
using Caraxes.Core.Nemesis;
using Caraxes.Core.Verdict;
using Caraxes.Core.Workload;

namespace Caraxes.Core.Scenario;

/// <summary>Whole-scenario outcome: the workload's own exit-code verdict plus the harness's read
/// of the collected artifacts, so a caller (and the process exit code) can act on one value.</summary>
public sealed record ScenarioVerdict(
    bool Passed,
    int WorkloadExitCode,
    bool SummaryValid,
    bool ReconciliationPassed,
    string RunDirectory,
    IReadOnlyList<string> Notes)
{
    /// <summary>Fault-window correlation for a run that had a nemesis; null for a fault-free baseline.</summary>
    public Caraxes.Core.Verdict.FaultAnalysis? Analysis { get; init; }

    /// <summary>An Elle run's committed transactions (the history's <c>:ok</c> count); null for every
    /// other shape, and for a run that wrote no history statistics.</summary>
    public long? CommittedTxns { get; init; }

    /// <summary>Seconds the Elle run measured; null as for <see cref="CommittedTxns"/>.</summary>
    public double? MeasuredSeconds { get; init; }

    /// <summary>Elle's <c>valid?</c> for an Elle run (<c>true</c>, <c>false</c>, <c>unknown</c>), or why
    /// there is none; null for every other shape.</summary>
    public string? ElleVerdict { get; init; }
}

/// <summary>
/// Runs a scenario end to end: stand the cluster up, seed the dataset, drive the measured
/// workload, collect its artifacts, render a verdict, and (by default) tear the cluster down.
/// Teardown runs even when the workload fails — a scenario that leaves a fleet running on every
/// failure would exhaust a laptop across a matrix run — unless <c>teardown: false</c> asked to
/// keep it for inspection.
/// </summary>
public sealed class ScenarioRunner
{
    private readonly ScenarioSpec scenario;

    private readonly string runDir;

    private readonly ClusterOrchestrator orchestrator;

    /// <summary>Host load sampled before the harness started anything of its own — the only reading
    /// that describes competing work rather than this run's own. See <see cref="GradeHostLoad"/>.</summary>
    private HostLoadSample? ambientHostLoad;

    /// <summary>Watches for the host being suspended mid-run, which silently invalidates every rate
    /// and latency the run reports. See <see cref="SuspendDetector"/>.</summary>
    private SuspendDetector? suspendDetector;

    /// <summary>
    /// <paramref name="runTag"/> suffixes the run directory, so repeated runs of one scenario keep
    /// their artifacts instead of overwriting each other.
    ///
    /// <para>A baseline is established by repetition — the plan asks for at least three matched runs
    /// and a reported median, range and variation — and without a tag the second run deletes the
    /// first run's evidence before producing its own. The cluster directory is deliberately not
    /// tagged: runs are sequential and each tears its fleet down, so they share one cluster identity.</para>
    /// </summary>
    public ScenarioRunner(ScenarioSpec scenario, string? runRoot = null, string? runTag = null)
    {
        this.scenario = scenario;
        string root = runRoot ?? Path.Combine(Environment.CurrentDirectory, "runs");
        string directoryName = string.IsNullOrWhiteSpace(runTag) ? scenario.Name : $"{scenario.Name}-{Sanitize(runTag)}";
        runDir = Path.Combine(root, "scenarios", directoryName);
        // A scenario's backups live beside its other artifacts, so a tagged repetition keeps its own
        // catalog and restore instead of sharing (and clearing) one under the cluster directory.
        orchestrator = new ClusterOrchestrator(
            scenario.Cluster, Path.Combine(root, "clusters"),
            scenario.Cluster.Backups ? Path.Combine(runDir, "backups") : null);
    }

    /// <summary>Keeps a tag usable as a directory name; anything else becomes a hyphen.</summary>
    public static string Sanitize(string tag)
        => string.Concat(tag.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));

    public async Task<ScenarioVerdict> RunAsync(bool skipBuild = false, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(runDir);
        List<string> notes = [];

        // Started before anything is built or brought up, so the watch covers the whole run rather
        // than only its measured window — a host that sleeps during the image build or the seed
        // invalidates the run just as thoroughly as one that sleeps mid-workload.
        suspendDetector = SuspendDetector.Start();

        // Ambient host load, sampled before the harness starts anything of its own. A machine already
        // busy with unrelated work distorts every number this run produces, and nothing else in the
        // harness can see it: the generator reports its own health, and a load average from inside the
        // container describes the Docker VM rather than the host it competes on.
        HostLoadSample? hostLoad = HostLoad.Read();
        ambientHostLoad = hostLoad;
        if (hostLoad is null)
        {
            notes.Add("ambient host load was not measured on this platform; contention cannot be ruled out");
        }
        else if (HostLoad.IsContended(hostLoad))
        {
            notes.Add(
                $"HOST WAS BUSY BEFORE THE RUN: load {hostLoad.One:N2} over {hostLoad.ProcessorCount} core(s) " +
                $"({hostLoad.PerCore:P0} per core). Unrelated work competed with this measurement; treat its " +
                "throughput as a lower bound and re-run on a quiet machine before quoting a number.");
        }
        else
        {
            notes.Add($"ambient host load before the run: {hostLoad.One:N2} over {hostLoad.ProcessorCount} core(s)");
        }

        ClusterPlan plan = orchestrator.Plan;
        WorkloadRunner workload = new(plan, Path.Combine(runDir, "workload-bin"));
        string artifactsDir = Path.Combine(runDir, "artifacts");

        WorkloadInvocation? init = null;
        WorkloadInvocation? run = null;

        try
        {
            // Publish the workload while the image builds is not worth the concurrency here; keep
            // the flow linear and legible — a scenario is dominated by the measured window.
            await workload.EnsurePublishedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await orchestrator.UpAsync(skipBuild, cancellationToken: cancellationToken).ConfigureAwait(false);

            init = await workload.InitAsync(scenario, artifactsDir, cancellationToken).ConfigureAwait(false);
            if (!init.Ok)
            {
                notes.Add($"init failed (exit {init.ExitCode}); dataset was not seeded, so the run was skipped");
                return Finalize(new ScenarioVerdict(false, init.ExitCode, false, false, runDir, notes), init, run);
            }

            await SettleAsync(plan, notes, cancellationToken).ConfigureAwait(false);

            run = await RunWorkloadWithNemesisAsync(workload, plan, artifactsDir, notes, cancellationToken)
                .ConfigureAwait(false);

            // After the load stops and before teardown: the only window in which deferred work can be
            // seen draining, and the only collection the harness must do itself — the workload
            // container that scraped during the run has exited by now.
            if (scenario.DrainObservationSeconds > 0)
                notes.AddRange(await DrainObserver.ObserveAsync(
                    plan,
                    Path.Combine(artifactsDir, "run"),
                    TimeSpan.FromSeconds(scenario.DrainObservationSeconds),
                    TimeSpan.FromSeconds(scenario.DrainObservationIntervalSeconds),
                    cancellationToken).ConfigureAwait(false));

            // Still up, and quiescent: no writer is left, so the primary key and every index it is compared
            // with hold still while they are read, and a job a fault interrupted has had its chance to resume.
            if (scenario.SchemaVerify is not null)
            {
                Console.WriteLine("==> verifying the schema changes on the live cluster");
                List<NodePlan> schemaNodes = plan.Nodes.Concat(nemesisContext?.JoinedNodes.Select(j => j.Node) ?? []).ToList();
                schemaVerify = await new Caraxes.Core.Schema.SchemaVerifier(scenario.SchemaVerify, scenario.Workload.Database, schemaNodes)
                    .VerifyAsync(nemesisContext?.SqlStatements ?? [], Path.Combine(artifactsDir, "run", "schema-verify.json"), cancellationToken)
                    .ConfigureAwait(false);
            }

            // Still up, and quiescent, for the same reason: every migration is whole or absent on every node.
            if (nemesisContext?.Migrations is { Count: > 0 } migrations)
            {
                Console.WriteLine("==> verifying the migrations on the live cluster");
                List<NodePlan> migrationNodes = plan.Nodes.Concat(nemesisContext.JoinedNodes.Select(j => j.Node)).ToList();
                migrationVerify = await new Caraxes.Core.Schema.MigrationVerifier(
                        scenario.Workload.Database, migrationNodes, TimeSpan.FromSeconds(180), TimeSpan.FromSeconds(60))
                    .VerifyAsync(migrations, Path.Combine(artifactsDir, "run", "migration-verify.json"), cancellationToken)
                    .ConfigureAwait(false);
            }

            // Still up, and quiescent: every node is read back for what the DDL transactions left.
            if (ddlDriver is not null && ddlDriver.SetupError is null)
            {
                Console.WriteLine("==> reading the end state of the DDL workload on the live cluster");
                List<NodePlan> ddlNodes = plan.Nodes.Concat(nemesisContext?.JoinedNodes.Select(j => j.Node) ?? []).ToList();
                await ddlDriver.VerifyEndStateAsync(ddlNodes, cancellationToken).ConfigureAwait(false);
            }

            if (editionsDriver is not null && editionsDriver.SetupError is null)
            {
                Console.WriteLine("==> reading the end state of the edition migrations on the live cluster");
                List<NodePlan> editionNodes = plan.Nodes.Concat(nemesisContext?.JoinedNodes.Select(j => j.Node) ?? []).ToList();
                await editionsDriver.VerifyEndStateAsync(editionNodes, cancellationToken).ConfigureAwait(false);
            }

            // Still up, and quiescent: the chain is closed over the final ledger and the live
            // fingerprint is read now, so the rehearsal after teardown has something exact to match.
            if (scenario.BackupVerify is not null)
            {
                Console.WriteLine("==> verifying the backup chain on the live cluster");
                backupVerifier = new Caraxes.Core.Backup.BackupVerifier(scenario, plan, orchestrator, runDir);
                backupVerify = await backupVerifier.VerifyLiveAsync(
                    Path.Combine(runDir, "timeline.jsonl"), nemesisContext?.JoinedNodes ?? [], cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Before teardown, always: the log dies with the container, and the run that most needs
            // it is the one that just failed. Captured even when teardown is off, so a run directory
            // is self-contained evidence rather than a pointer to a fleet someone will later remove.
            if (scenario.CaptureNodeLogs)
            {
                Console.WriteLine("==> capturing node logs");
                IReadOnlyList<string> captureNotes = await orchestrator
                    .CaptureLogsAsync(Path.Combine(artifactsDir, "run"), scenario.NodeLogTail, cancellationToken,
                        nemesisContext?.LaunchedNodes)
                    .ConfigureAwait(false);

                notes.AddRange(captureNotes);
            }
            else
            {
                notes.Add(
                    "node logs were not captured (capture_node_logs: false); log-only diagnostics for " +
                    "this run are gone once the cluster is torn down");
            }

            if (scenario.Teardown)
            {
                Console.WriteLine("==> tearing down cluster");
                try
                {
                    await orchestrator.DownAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    notes.Add($"teardown reported: {e.Message}");
                }
            }
            else
            {
                notes.Add("cluster left running (teardown: false); tear down with: caraxes down --spec <cluster>");
            }
        }

        // After teardown, because the rehearsal fleet takes the live fleet's addresses: boot the
        // cluster from the restore and read it back.
        if (backupVerifier is not null && backupVerify is not null && scenario.Teardown)
        {
            Console.WriteLine("==> backup verify: disaster-recovery rehearsal from the restore");
            backupVerify = await backupVerifier.RehearseAsync(backupVerify, cancellationToken).ConfigureAwait(false);
        }

        // After teardown: Elle needs only the history, and a long check should not hold a fleet up.
        if (scenario.Workload.IsElleKind && scenario.Elle.Enabled && run is not null)
        {
            string model = ElleSpec.ModelFor(scenario.Workload.Kind);
            Console.WriteLine(
                $"==> checking the history with Elle ({model}, {scenario.Elle.EffectiveConsistencyModels(scenario.EffectiveIsolation)})");
            elleResult = await ElleCheck.RunAsync(
                scenario.Elle, scenario.EffectiveIsolation, model, Path.Combine(artifactsDir, "run"),
                $"{plan.ProjectName}-elle", cancellationToken).ConfigureAwait(false);
        }

        ScenarioVerdict verdict = BuildVerdict(run!, artifactsDir, notes);
        ddlDriver?.Dispose();
        editionsDriver?.Dispose();
        return Finalize(verdict, init, run);
    }

    /// <summary>The transactional DDL workload, when the scenario runs one; built per run.</summary>
    private Caraxes.Core.Ddl.DdlDriver? ddlDriver;

    private Caraxes.Core.Ddl.DdlCheckResult? ddlResult;

    /// <summary>The edition migrations, when the scenario runs them; built per run.</summary>
    private Caraxes.Core.Editions.EditionsDriver? editionsDriver;

    private Caraxes.Core.Editions.EditionsResult? editionsResult;

    private string? editionsError;

    /// <summary>Elle's verdict on an append run's history; null when no check ran.</summary>
    private ElleResult? elleResult;

    /// <summary>What the faults needed beyond their targets, and the nodes they added; built per run.</summary>
    private NemesisContext? nemesisContext;

    /// <summary>The backup verification, when the scenario asked for one.</summary>
    private Caraxes.Core.Backup.BackupVerifier? backupVerifier;

    private Caraxes.Core.Backup.BackupVerifyResult? backupVerify;

    /// <summary>The schema verification, when the scenario asked for one.</summary>
    private Caraxes.Core.Schema.SchemaVerifyResult? schemaVerify;

    private Caraxes.Core.Schema.MigrationVerifyResult? migrationVerify;

    /// <summary>
    /// Waits for partition leadership to settle before the measured window opens, and records where it
    /// settled.
    ///
    /// <para>This sits after seeding on purpose. A node reports ready long before leadership is
    /// resolved, and seeding creates the very tables whose ranges then have to be placed — so the
    /// settlement that matters is the one that follows the data, not the one that follows startup.</para>
    ///
    /// <para>Best effort by design: an unsettled cluster still runs, and the note says leadership had
    /// not resolved. A scenario that refused to start would report nothing at all, which is worse
    /// evidence than a run with a caveat attached.</para>
    /// </summary>
    private async Task SettleAsync(ClusterPlan plan, List<string> notes, CancellationToken cancellationToken)
    {
        if (scenario.SettleSeconds <= 0)
        {
            notes.Add("leader settling skipped (settle_seconds: 0); the measured window may include an election");
            return;
        }

        Console.WriteLine($"==> waiting up to {scenario.SettleSeconds}s for partition leadership to settle");
        using HttpProbes probes = new();

        // Waits for leadership to be spread, not merely resolved. Both conditions share the one
        // budget: a cluster that resolves instantly and sits concentrated has not settled into
        // anything a capacity run can measure, and the balancer needs the idle seconds after seeding
        // to move it — which is time this wait was already spending.
        List<string> nodeNames = plan.Nodes.Select(n => n.Name).ToList();
        Caraxes.Core.LeaderBalance.LeaderSnapshot snapshot = await Caraxes.Core.LeaderBalance.LeaderObservation
            .WaitForSpreadAsync(plan, probes, TimeSpan.FromSeconds(scenario.SettleSeconds), cancellationToken)
            .ConfigureAwait(false);

        string placement = snapshot.Format(nodeNames);
        leadershipSpread = Caraxes.Core.LeaderBalance.LeaderObservation.IsSpread(snapshot, nodeNames);

        if (leadershipSpread)
        {
            notes.Add($"leadership settled and spread before the measured window: {placement}");
        }
        else if (snapshot.TotalPartitions > 0 && snapshot.ResolvedPartitions == snapshot.TotalPartitions)
        {
            notes.Add(
                $"leadership resolved but did NOT spread within {scenario.SettleSeconds}s: {placement}; " +
                "every partition has a leader, but they are not distributed across the nodes");
        }
        else
        {
            notes.Add(
                $"leadership had NOT settled after {scenario.SettleSeconds}s: {placement}; " +
                "the measured window may include an election");
        }

        // Leadership concentrated on one node is the hot-partition condition, and it is invisible in a
        // throughput number: the run reads as a three-node result while one node's disk and Raft
        // group did all the durable work. Naming it here means a later reader does not have to infer
        // it from the per-node series.
        if (nodeNames.Count > 1 && snapshot.ResolvedPartitions > 1)
        {
            string busiest = nodeNames.OrderByDescending(snapshot.LeadersOn).First();
            if (snapshot.LeadersOn(busiest) == snapshot.ResolvedPartitions)
                notes.Add(
                    $"every resolved partition is led by '{busiest}'; this run loads one leader, so its " +
                    "throughput is that node's capacity rather than the cluster's");
            else if (snapshot.Imbalance(nodeNames) > 1)
                notes.Add($"leadership is uneven across nodes ({placement}); expect one node to carry more durable work");
        }

        Console.WriteLine($"    {placement}");
    }

    /// <summary>
    /// Runs the measured workload with the node monitor sampling health and memory alongside it,
    /// and, if the scenario has a nemesis, drives its fault schedule concurrently. The nemesis is
    /// timed from the workload's launch; when the workload container exits, the nemesis is
    /// signalled to stop and heals everything still in effect before this returns — so the cluster
    /// is quiescent (if not torn down) by the time the verdict is read. The monitor runs for
    /// every scenario, fault-free ones included: the health series is what lets the verdict catch
    /// a node that died while its container stayed <c>Up</c>.
    /// </summary>
    private IReadOnlyList<PlacementSample> placementSamples = [];

    /// <summary>The ranges of the tables that <c>checks.require_split</c> watches; empty when it is off.</summary>
    private IReadOnlyList<RangeSample> rangeSamples = [];

    private IReadOnlyList<HostIoSample> hostIoSamples = [];

    /// <summary>Whether leadership was spread across the nodes when the measured window opened. Set
    /// by the settle step; graded only when the scenario asks for it.</summary>
    private bool leadershipSpread;

    private async Task<WorkloadInvocation> RunWorkloadWithNemesisAsync(
        WorkloadRunner workload, ClusterPlan plan, string artifactsDir, List<string> notes, CancellationToken cancellationToken)
    {
        using HttpProbes probes = new();
        NodeMonitor monitor = new(plan, probes, runDir);
        string timelinePath = Path.Combine(runDir, "timeline.jsonl");

        // Both side tasks stop when the workload finishes; heal-on-stop runs inside NemesisRunner
        // with a fresh token, so cancelling here never leaves a fault un-healed.
        using CancellationTokenSource sideStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Watched across the whole invocation, graded over the measured window alone. Warm-up is
        // exactly when leadership is expected to move, so grading it would report churn the run
        // deliberately paid for outside its numbers.
        PlacementPoller placementPoller = new(plan);

        // Only for a scenario that requires a split: the sampling runs SQL on every node, which a scenario
        // that does not grade the answer must not pay for.
        RangePoller? rangePoller = scenario.Checks.RequireSplit
            ? new RangePoller(plan, scenario.Workload.Database, SplitTables())
            : null;

        // The host's disk, sampled alongside the nodes: the one series that can say whether a
        // mid-run change in Raft write cost came from the device the whole cluster shares.
        HostIoMonitor hostIo = new(runDir);

        Task<WorkloadInvocation> workloadTask = workload.RunAsync(scenario, artifactsDir, "run", cancellationToken);

        // Device preconditioning overlaps the workload's warm-up on purpose: the ballast fills the
        // device's write cache, and the warm-up's own writes keep it from folding back before the
        // measured window opens. Started after the workload so that no idle gap sits between them.
        Task<DevicePreconditioner.Result>? preconditionTask = scenario.PreconditionDeviceGb > 0
            ? new DevicePreconditioner(runDir, scenario.PreconditionDeviceGb).RunAsync(cancellationToken)
            : null;
        Task monitorTask = monitor.RunAsync(sideStop.Token);
        Task placementTask = placementPoller.RunAsync(sideStop.Token);
        Task? rangeTask = rangePoller?.RunAsync(sideStop.Token);
        Task hostIoTask = hostIo.RunAsync(sideStop.Token);
        nemesisContext = new NemesisContext(
            probes, orchestrator, TimeSpan.FromSeconds(scenario.BackupVerify?.RestoreTimeoutSeconds ?? 3600), scenario.Workload.Database);

        // Started with the nemesis, so its clock and the timeline's start together.
        Task? ddlTask = null;
        if (scenario.Ddl is not null)
        {
            ddlDriver = new Caraxes.Core.Ddl.DdlDriver(
                scenario.Ddl, scenario.Workload.Database, scenario.Workload.Warmup, scenario.Workload.Duration, plan.Nodes,
                Path.Combine(runDir, "ddl-history.jsonl"));
            nemesisContext.DdlHistory = ddlDriver.History;
            nemesisContext.DdlNow = ddlDriver.Now;
            nemesisContext.DdlStager = ddlDriver.FindStager;
            ddlTask = ddlDriver.RunAsync(sideStop.Token, cancellationToken);
        }

        Task? editionsTask = null;
        if (scenario.Editions is not null)
        {
            editionsDriver = new Caraxes.Core.Editions.EditionsDriver(
                scenario.Editions, scenario.Workload.Database, scenario.Workload.Warmup, scenario.Workload.Duration, plan.Nodes,
                Path.Combine(runDir, "editions-history.jsonl"), Environment.TickCount & 0xffff);
            nemesisContext.EditionGate = editionsDriver.Gate;
            editionsTask = editionsDriver.RunAsync(sideStop.Token, cancellationToken);
        }

        Task? nemesisTask = scenario.Nemesis is null
            ? null
            : new NemesisRunner(plan, nemesisContext).RunAsync(scenario.Nemesis, timelinePath, sideStop.Token);

        WorkloadInvocation result;
        try
        {
            result = await workloadTask.ConfigureAwait(false);
        }
        finally
        {
            sideStop.Cancel();
            try
            {
                if (nemesisTask is not null)
                    await nemesisTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // The nemesis is best-effort decoration around the workload; its failure is a note,
                // never the thing that decides the verdict.
                notes.Add($"nemesis reported: {e.Message}");
            }

            try
            {
                if (ddlTask is not null)
                    await ddlTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                notes.Add($"ddl driver reported: {e.GetType().Name}: {e.Message}");
            }

            try
            {
                if (editionsTask is not null)
                    await editionsTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                editionsError = e.ToString();
            }

            try
            {
                await monitorTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                notes.Add($"node monitor reported: {e.Message}");
            }

            try
            {
                await placementTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                notes.Add($"placement watch reported: {e.Message}");
            }

            try
            {
                if (rangeTask is not null)
                    await rangeTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                notes.Add($"range watch reported: {e.Message}");
            }

            try
            {
                await hostIoTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                notes.Add($"host I/O monitor reported: {e.Message}");
            }

            if (preconditionTask is not null)
            {
                try
                {
                    DevicePreconditioner.Result pre = await preconditionTask.ConfigureAwait(false);
                    notes.Add($"device preconditioned: {pre.Bytes / (1024.0 * 1024 * 1024):N0} GiB written to {pre.Device} at {pre.MegabytesPerSecond:N0} MB/s, finished {pre.EndUtc:HH:mm:ss}Z (must precede measureStartUtc; p3c regime checks)");
                }
                catch (Exception e)
                {
                    notes.Add($"device preconditioning failed: {e.Message}");
                }
            }
        }

        notes.Add(hostIo.Device is null
            ? "host I/O was not sampled (no block device resolved for the run directory)"
            : $"host I/O sampled on {hostIo.Device}: {hostIo.Samples.Count} sample(s) in host-io.csv");

        placementSamples = placementPoller.Samples;
        rangeSamples = rangePoller?.Samples ?? [];
        hostIoSamples = hostIo.Samples;

        if (scenario.Nemesis is not null)
            notes.Add($"nemesis timeline: {timelinePath}");
        return result;
    }

    /// <summary>
    /// Reports whether the topology held for the measured window, from the samples taken alongside it.
    ///
    /// <para>Cut to the run's own anchor rather than to the scenario's configured warm-up, because the
    /// workload decides when measurement began and a slow seed would put a computed window in the
    /// wrong place. Without an anchor the samples are graded whole and the note says so — a wider
    /// window can only over-report movement, never hide it.</para>
    ///
    /// <para>A note, not a verdict. A topology that moved does not make a run invalid; it makes its
    /// number an average of two clusters, which is a thing the reader has to know and the harness
    /// cannot decide for them.</para>
    /// </summary>
    private void GradePlacementStability(string artifactsDir, List<string> notes)
    {
        if (placementSamples.Count == 0)
            return;

        MeasuredWindow? window = WorkloadArtifacts.ReadMeasuredWindow(Path.Combine(artifactsDir, "run"));

        IReadOnlyList<PlacementSample> measured = window is null
            ? placementSamples
            : placementSamples.Where(sample => window.Contains(sample.Utc)).ToList();

        PlacementStability stability = PlacementWatch.Grade(measured);
        notes.Add(window is null
            ? $"{stability.Note} (graded over the whole run: it recorded no measured-window anchor)"
            : stability.Note);
    }

    /// <summary>
    /// Reports the splits and replica moves the run's placement samples prove, and fails the run as
    /// vacuous when the scenario requires one of them and the samples show none.
    ///
    /// <para>A green run that never split, or never moved a replica, is not evidence that splitting or
    /// moving is safe. It is a pass on the default path under a name that claims more. Graded over the
    /// whole invocation, not the measured window: the question is whether the path ran, and a split in
    /// the warm-up still ran under the workload. Too few samples to compare fails a required check too,
    /// because "not watched" must never read as "watched and present".</para>
    ///
    /// <para>The two checks read different samples. A replica move shows in the partition placement. A split is
    /// read from the ranges of the tables the scenario is about (<see cref="RangeWatch"/>), because a new
    /// partition does not say which table split.</para>
    /// </summary>
    private void GradeTopologyEvidence(List<string> notes, ref bool passed)
    {
        bool requireSplit = scenario.Checks.RequireSplit;
        bool requireMove = scenario.Checks.RequireReplicaMove;

        TopologyEvidence evidence = PlacementWatch.Evidence(placementSamples);
        bool anyEvidence = evidence.PartitionsAppeared.Count > 0 || evidence.Moves.Count > 0;
        if (!requireSplit && !requireMove && !anyEvidence)
            return;

        notes.Add(evidence.Format());

        if (requireSplit)
        {
            SplitEvidence splits = RangeWatch.Evidence(rangeSamples, SplitTables());
            notes.Add(splits.Format());

            if (!splits.Found)
            {
                passed = false;
                string others = evidence.PartitionsAppeared.Count == 0
                    ? ""
                    : "The partition(s) that appeared belong to another table or to a split attempt that did not commit. ";
                notes.Add(
                    $"  CHECK FAILED: VACUOUS — checks.require_split is on and no split of {string.Join(", ", SplitTables())} was observed while the workload ran. " +
                    $"{others}This run did not exercise splits; check the split thresholds, 'RangeSplitTrigger: SplitAsync failed' in the node logs, " +
                    "and SHOW ENGINE STATS kahuna.range.splits.");
            }
        }

        if (requireMove && evidence.Moves.Count == 0)
        {
            passed = false;
            notes.Add(
                "  CHECK FAILED: VACUOUS — checks.require_replica_move is on and no replica set changed while the workload ran. " +
                "This run did not exercise replica moves; it needs more nodes than the replication factor and a fault that makes the planner move.");
        }
    }

    /// <summary>The tables whose splits satisfy <c>checks.require_split</c>.</summary>
    private IReadOnlyList<string> SplitTables() =>
        scenario.Checks.SplitTables.Count > 0 ? scenario.Checks.SplitTables : scenario.Workload.OperationTables();

    /// <summary>
    /// Fails a run that started with leadership concentrated on one node, when the scenario asked for
    /// it to be spread.
    ///
    /// <para>Opt-in for the same reason the quiet-host and client-headroom checks are: a reliability
    /// scenario still answers its question on a lopsided cluster, and some scenarios concentrate
    /// leadership deliberately. A <b>capacity</b> run cannot — one node leading every partition means
    /// the number it produces is that node's, whatever the request distribution looks like.</para>
    /// </summary>
    private void GradeLeadershipSpread(List<string> notes, ref bool passed)
    {
        if (!scenario.Checks.RequireSpreadLeadership || leadershipSpread)
            return;

        passed = false;
        notes.Add(
            "FAIL: leadership was not spread across the nodes when the measured window opened " +
            "(checks.require_spread_leadership). One node leading every partition makes this run a " +
            "measurement of that node, not of the cluster — raise settle_seconds to give the leader " +
            "balancer more idle time, or re-run.");
    }

    private ScenarioVerdict BuildVerdict(WorkloadInvocation run, string artifactsDir, List<string> notes)
    {
        string outputDir = Path.Combine(artifactsDir, "run");

        WorkloadSummary? summary = WorkloadArtifacts.ReadSummary(outputDir);
        ReconciliationSummary? reconciliation = WorkloadArtifacts.ReadReconciliation(outputDir);

        if (summary is null)
        {
            notes.Add("no summary.json produced; the workload likely crashed before writing artifacts");
            return new ScenarioVerdict(false, run.ExitCode, false, false, runDir, notes);
        }

        bool reconciliationPassed = reconciliation?.Passed ?? false;

        notes.Add(
            $"completed {summary.Completed:N0} ops ({summary.AchievedOpsPerSec:N0}/s), " +
            $"{summary.Conflicts:N0} conflicts, {summary.Indeterminate:N0} indeterminate, " +
            $"{summary.Failed:N0} failed ({summary.DomainErrors} domain, {summary.InternalErrors} internal)");

        foreach (string warning in summary.ValidityWarnings)
            notes.Add($"validity warning: {warning}");

        if (reconciliation is { Passed: false })
            foreach (string failure in reconciliation.Failures)
                notes.Add($"reconciliation failure: {failure}");

        // Said out loud in every case, because its absence is the finding that matters most: a run
        // without the probe has not tested scan visibility under load at all, and "reconciliation
        // passed" then means less than it reads.
        if (reconciliation?.ScanProbe is ScanProbeSummary probe)
            notes.Add(
                $"scan probe: {(probe.Passed ? "PASS" : "FAIL")} — {probe.Probes:N0} COUNT(*) probe(s) on " +
                $"{probe.Gateways} gateway(s), {probe.InWindowProbes:N0} in the window, {probe.Short:N0} short, " +
                (probe.Over > 0 ? $"{probe.Over:N0} over, " : "") +
                $"{probe.Errors:N0} failed, lowest count {probe.MinRows:N0}, " +
                $"{probe.MeanElapsedMs:N0} ms mean / {probe.MaxElapsedMs:N0} ms max");
        else if (reconciliation is not null)
            notes.Add("scan probe: not run — scan visibility under load was not tested (set workload.scan_probe_interval)");

        // The findings themselves are already reconciliation failures; this says what was moved and read.
        if (reconciliation?.Tokens is TokenSummary tokens)
            notes.Add(
                $"tokens: {(tokens.Passed ? "PASS" : "FAIL")} — {tokens.Rows:N0} row(s) for {tokens.Tokens:N0} token(s), " +
                $"{tokens.Committed:N0} move(s) committed " +
                $"({string.Join(", ", tokens.MovesByKind.Select(kv => $"{kv.Key} {kv.Value:N0}"))}), " +
                $"{tokens.Indeterminate:N0} indeterminate, {tokens.ConflictRetries:N0} conflict retries, " +
                $"{tokens.ConflictFinal:N0} gave up, {tokens.Reads:N0} lookup(s) with {tokens.ReadViolations:N0} violation(s) (token-ledger.csv)");
        else if (scenario.Workload.Kind == "tokens")
            notes.Add("tokens: NO VERDICT — reconciliation.json carries no token result");

        // The TPC-H verdict. A wrong answer and an unverified query are already reconciliation failures;
        // this says how much was checked, and names the slowest queries so the run reads without tpch.json.
        if (reconciliation?.Tpch is TpchSummary tpch)
        {
            TpchReport? report = WorkloadArtifacts.ReadTpch(outputDir);
            notes.Add(
                $"tpch: {(tpch.Passed ? "PASS" : "FAIL")} — {tpch.QueriesChecked} of {tpch.QueriesEnabled} query(ies) verified in the window, " +
                $"{tpch.Verified:N0} verified execution(s)" +
                (report is not null ? $" at scale {report.Scale} ({report.QueriesPerHour:N0} per hour)" : "") +
                $", {tpch.Errors:N0} error(s), {tpch.Mismatches:N0} mismatch(es) (tpch.json)");
            if (report is not null && report.Queries.Count > 0)
                notes.Add(
                    "tpch slowest (p50): " + string.Join(", ", report.Queries
                        .Where(q => q.Verified > 0).OrderByDescending(q => q.P50Ms).Take(5)
                        .Select(q => $"{q.Query} {q.P50Ms:N0} ms")));
        }
        else if (scenario.Workload.Kind == "tpch" && reconciliation is not null)
            notes.Add("tpch: NO VERDICT — reconciliation.json carries no TPC-H result (older workload build?)");

        // The TPC-C verdict. A broken consistency condition, an anomaly and an unfinished transaction type
        // are already reconciliation failures; this says how much was checked and what the mix achieved.
        if (reconciliation?.Tpcc is TpccSummary tpcc)
        {
            TpccReport? report = WorkloadArtifacts.ReadTpcc(outputDir);
            notes.Add(
                $"tpcc: {(tpcc.Passed ? "PASS" : "FAIL")} — {tpcc.Warehouses} warehouse(s) at scale {tpcc.Scale}, " +
                $"{tpcc.Committed:N0} commit(s) in the window" +
                (report is not null
                    ? $" ({report.NewOrdersPerMinute:N0} New-Orders per minute, {report.TransactionsPerSecond:N1} transactions/s)"
                    : "") +
                $", {tpcc.Undecided:N0} undecided, {tpcc.Conflicts:N0} conflict(s) past the retries, {tpcc.Errors:N0} error(s), " +
                $"{tpcc.Anomalies:N0} anomaly(ies), {tpcc.ConditionViolations:N0} violation(s) in {tpcc.ConditionsChecked:N0} " +
                $"consistency case(s)" + (tpcc.Status == "verified" ? "" : $" — final state {tpcc.Status}") + " (tpcc.json)");
            if (report is not null && report.Transactions.Count > 0)
                notes.Add(
                    "tpcc p50/p99: " + string.Join(", ", report.Transactions
                        .Select(t => $"{t.Transaction} {t.P50Ms:N0}/{t.P99Ms:N0} ms" + (t.Retries > 0 ? $" ({t.Retries:N0} retries)" : ""))));
        }
        else if (scenario.Workload.Kind == "tpcc" && reconciliation is not null)
            notes.Add("tpcc: NO VERDICT — reconciliation.json carries no TPC-C result (older workload build?)");

        // The Elle shapes' final-state verdict. Its failures already fail reconciliation; this says what
        // was read and what was found, so a reader sees a lost append or a duplicate row by name.
        if (reconciliation?.Elle is QuiescentSummary quiescent)
            notes.Add(
                $"elle final state: {(quiescent.Passed ? "PASS" : "FAIL")}" +
                (quiescent.Status == "verified" ? "" : $" ({quiescent.Status})") +
                $" — {quiescent.KeysRead:N0} key(s) read back ({quiescent.Keys:N0} with writes), {quiescent.RowsPresent:N0} present; " +
                $"{quiescent.OkWrites:N0} acknowledged / {quiescent.InfoWrites:N0} unresolved / {quiescent.FailWrites:N0} refused write(s); " +
                $"{quiescent.LostWrites:N0} lost, {quiescent.AbortedVisible:N0} refused-but-visible, {quiescent.GarbageValues:N0} garbage, " +
                $"{quiescent.DuplicateRows:N0} duplicate row(s), {quiescent.PathMismatches:N0} access-path mismatch(es), " +
                $"{quiescent.RealtimeStaleFinals:N0} real-time stale final(s)");
        else if (scenario.Workload.IsElleKind && reconciliation is not null)
            notes.Add("elle final state: NO VERDICT — reconciliation.json carries no final-state result (older workload build?)");

        // A scenario passes when the workload accepted the run AND reconciliation held — that is the
        // real consistency guard (versions, row count, accounting all balanced). Internal errors get
        // graded by context: with NO fault injected, an internal error is unexplained and damns the
        // run (a server-side defect the workload's own validity does not catch); UNDER a fault, a few
        // client-side disposal races as connections are torn down are expected collateral, so they are
        // surfaced loudly but do not by themselves flip a consistent, reconciled run to FAIL.
        bool faultFree = scenario.Nemesis is null;
        bool internalErrorsOk = summary.InternalErrors == 0 || !faultFree;

        if (summary.InternalErrors > 0)
            notes.Add(faultFree
                ? $"{summary.InternalErrors} internal error(s) with no fault injected — fails the run; inspect errors.json"
                : $"{summary.InternalErrors} internal error(s) tolerated under fault (reconciliation still held); inspect errors.json");

        bool passed = run.Ok && summary.Valid && reconciliationPassed && internalErrorsOk;

        // Resilience: for a run with faults, correlate the nemesis timeline with the per-second series
        // and hold every fault to the scenario's recovery/availability rules. A run can be perfectly
        // consistent yet still fail its purpose (a follower death that took two minutes to recover, or
        // a fault window with a total outage), so these are first-class pass/fail conditions.
        Verdict.FaultAnalysis? analysis = null;
        if (scenario.Nemesis is not null)
        {
            analysis = RunFaultCorrelation(outputDir, notes, ref passed);
            if (analysis is not null)
                WriteAnalysisReport(analysis);
        }

        ElleFacts? elleFacts = GradeElle(outputDir, reconciliation, notes, ref passed);
        GradeAddNode(notes, ref passed);
        GradeBackupVerify(notes, ref passed);
        GradeSqlStatements(notes, ref passed);
        GradeSplits(notes, ref passed);
        GradeMigrations(notes, ref passed);
        GradeDdl(outputDir, notes, ref passed);
        GradeEditions(outputDir, notes, ref passed);
        GradeSchemaVerify(outputDir, notes, ref passed);
        GradeDivergentApply(outputDir, notes, ref passed);
        GradeStaleBaseCommits(outputDir, notes, ref passed);
        GradeSuspend(notes, ref passed);
        GradeHostLoad(notes, ref passed);
        GradePlacementStability(artifactsDir, notes);
        GradeTopologyEvidence(notes, ref passed);
        GradeLeadershipSpread(notes, ref passed);
        GradeClusterFacts(outputDir, notes, ref passed);
        GradeClientHeadroom(outputDir, notes, ref passed);

        if (scenario.Checks.RequireNodeHealth)
            GradeNodeHealth(notes, ref passed);

        return new ScenarioVerdict(passed, run.ExitCode, summary.Valid, reconciliationPassed, runDir, notes)
        {
            Analysis = analysis,
            CommittedTxns = elleFacts?.Ok,
            MeasuredSeconds = elleFacts?.MeasuredSeconds,
            ElleVerdict = scenario.Workload.IsElleKind
                ? elleResult?.Valid ?? (elleResult?.Error is null ? "not run" : "no verdict")
                : null,
        };
    }

    /// <summary>
    /// Fails the run when the captured node logs hold a same-revision divergent apply (see
    /// <see cref="DivergentApplyCheck"/>), and writes every matched line to <c>divergent-applies.txt</c>. Runs for every
    /// workload. Without captured logs it cannot decide, and it says so instead of passing silently.
    /// </summary>
    private void GradeDivergentApply(string outputDir, List<string> notes, ref bool passed)
    {
        DivergentApplyResult result = DivergentApplyCheck.Scan(outputDir);
        if (!result.LogsFound)
        {
            notes.Add("divergent applies: NOT CHECKED — no node logs were captured (capture_node_logs: false or capture failed)");
            return;
        }

        if (result.Lines == 0)
        {
            notes.Add($"divergent applies: none in {CountLogs(outputDir)} node log(s)");
            return;
        }

        DivergentApplyCheck.WriteMatches(outputDir, Path.Combine(outputDir, "divergent-applies.txt"));
        string summary =
            $"{result.Lines} same-revision divergent apply line(s) on {result.Keys.Count} key(s) " +
            $"({string.Join(", ", result.LinesByNode.Select(n => $"{n.Key}={n.Value}"))}); an acknowledged write was " +
            "overwritten — see divergent-applies.txt";

        if (scenario.Checks.RequireNoDivergentApply)
        {
            notes.Add($"  CHECK FAILED: {summary}");
            passed = false;
        }
        else
        {
            notes.Add($"divergent applies (not required by this scenario): {summary}");
        }
    }

    /// <summary>
    /// Fails the run when the captured node logs show a commit that used a stale base and that the nodes disagree on
    /// (see <see cref="StaleBaseCommitCheck"/>), and writes every matched line to <c>stale-base-commits.txt</c>. Runs
    /// for every workload. The alarms of one node alone are reported and not graded.
    /// </summary>
    private void GradeStaleBaseCommits(string outputDir, List<string> notes, ref bool passed)
    {
        StaleBaseCommitResult result = StaleBaseCommitCheck.Scan(outputDir);
        if (!result.LogsFound)
        {
            notes.Add("stale-base commits: NOT CHECKED — no node logs were captured (capture_node_logs: false or capture failed)");
            return;
        }

        int ungraded = result.LoneLateVetoes.Count + result.SharedBundleRejections.Count;

        if (result.Graded == 0 && ungraded == 0)
        {
            notes.Add($"stale-base commits: none in {CountLogs(outputDir)} node log(s)");
            return;
        }

        StaleBaseCommitCheck.WriteMatches(outputDir, Path.Combine(outputDir, "stale-base-commits.txt"));

        if (result.Graded == 0)
            notes.Add($"stale-base commits: none that the nodes disagree on in {CountLogs(outputDir)} node log(s) — see stale-base-commits.txt");

        if (result.LoneLateVetoes.Count > 0)
            notes.Add(
                $"  not graded: {result.LoneLateVetoes.Count} late stale-base veto(es) that one node reports alone " +
                $"({NodeCounts(result.LoneLateVetoes)}); a node that replays its backlog after a restart reports them for commits its peers took in order");

        if (result.SharedBundleRejections.Count > 0)
            notes.Add(
                $"  not graded: {result.SharedBundleRejections.Count} bundled commit(s) rejected at apply as not held, each by more than one node " +
                $"({NodeCounts(result.SharedBundleRejections)}); the nodes reached the same verdict");

        if (result.Graded == 0)
            return;

        List<string> found = [];

        if (result.AcknowledgedStaleCommits.Count > 0)
            found.Add(
                $"{result.AcknowledgedStaleCommits.Count} acknowledged stale-base commit(s) that two or more nodes report " +
                $"({NodeCounts(result.AcknowledgedStaleCommits)}; first: key {result.AcknowledgedStaleCommits[0].Key}); a committed write was lost");

        if (result.DivergentBundleRejections.Count > 0)
            found.Add(
                $"{result.DivergentBundleRejections.Count} bundled commit(s) that one node alone rejected at apply as not held " +
                $"({NodeCounts(result.DivergentBundleRejections)}; first: key {result.DivergentBundleRejections[0].Key} on partition {result.DivergentBundleRejections[0].Partition}); " +
                "that node did not apply a commit its peers applied");

        string summary = string.Join("; ", found) + " — see stale-base-commits.txt";

        if (scenario.Checks.RequireNoStaleBaseCommit)
        {
            notes.Add($"  CHECK FAILED: {summary}");
            passed = false;
        }
        else
        {
            notes.Add($"stale-base commits (not required by this scenario): {summary}");
        }
    }

    /// <summary>How many of <paramref name="alarms"/> each node reported, as <c>camus1=17</c>.</summary>
    private static string NodeCounts(IReadOnlyList<StaleBaseAlarm> alarms) =>
        string.Join(", ", alarms
            .SelectMany(a => a.Nodes)
            .GroupBy(n => n, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}={g.Count()}"));

    private static int CountLogs(string outputDir) =>
        Directory.Exists(outputDir) ? Directory.GetFiles(outputDir, "node-log-*.txt").Length : 0;

    /// <summary>
    /// Fails a run in which a scheduled <c>add-node</c> did not produce a joined node. The nemesis is
    /// best-effort for faults that decorate the workload; a replacement that never joined is the
    /// scenario's claim not happening, so it is graded like a verification step.
    /// </summary>
    private void GradeAddNode(List<string> notes, ref bool passed)
    {
        int scheduled = scenario.Nemesis?.Events.Count(e => e.Fault == "add-node") ?? 0;
        if (scheduled == 0)
            return;

        (int injects, int errors) = FaultTimeline.Count(Path.Combine(runDir, "timeline.jsonl"), "add-node");
        int joined = nemesisContext?.JoinedNodes.Count ?? 0;
        notes.Add($"add-node: {scheduled} scheduled, {joined} joined as Voter, {errors} failed" +
                  (joined > 0 ? $" ({string.Join(", ", nemesisContext!.JoinedNodes.Select(j => $"{j.Node.Name} in {j.JoinSeconds:0.0} s"))})" : ""));
        if (errors > 0 || injects < scheduled || joined < scheduled)
        {
            notes.Add($"  CHECK FAILED: add-node: {scheduled - joined} of {scheduled} replacement node(s) did not join as Voter (see timeline.jsonl and the joiner's node log)");
            passed = false;
        }
    }

    /// <summary>
    /// Fails a run in which a scheduled <c>sql</c> statement did not do what its <c>expect</c> said, or
    /// never ran. The nemesis is best-effort for faults that decorate the workload; a schema change that
    /// was refused is the scenario's claim not happening, so it is graded like a verification step.
    /// </summary>
    private void GradeSqlStatements(List<string> notes, ref bool passed)
    {
        int scheduled = scenario.Nemesis?.Events.Count(e => e.Fault == "sql") ?? 0;
        if (scheduled == 0)
            return;

        IReadOnlyList<SqlStatementOutcome> outcomes = nemesisContext?.SqlStatements ?? [];
        notes.Add($"sql: {scheduled} scheduled, {outcomes.Count} ran, {outcomes.Count(o => o.Ok)} ok, " +
                  $"{outcomes.Count(o => o.Answered && !o.Ok)} refused, {outcomes.Count(o => !o.Answered)} cut");
        foreach (SqlStatementOutcome o in outcomes)
        {
            if (o.MetExpectation)
            {
                notes.Add($"  sql on {o.Node}: {o.Describe()}");
                continue;
            }

            notes.Add($"  CHECK FAILED: sql on {o.Node} (expect {o.Expect}): {o.Describe()}");
            passed = false;
        }

        if (outcomes.Count < scheduled)
        {
            notes.Add($"  CHECK FAILED: sql: {scheduled - outcomes.Count} of {scheduled} statement(s) never ran (see timeline.jsonl: a target that did not resolve, or a run that ended first)");
            passed = false;
        }
    }

    /// <summary>
    /// Fails a run in which a scheduled <c>split</c> did not commit a cutover. The fault exists to place a
    /// range move at a chosen moment; a run whose move never happened did not test what the scenario claims,
    /// whatever the ledger says, so it is graded like a verification step. A split with
    /// <c>split_required: false</c> is reported and not graded; <c>checks.require_split</c> is the check of a
    /// scenario that needs some split of its table and not that one.
    /// </summary>
    private void GradeSplits(List<string> notes, ref bool passed)
    {
        int scheduled = scenario.Nemesis?.Events.Count(e => e.Fault == "split") ?? 0;
        if (scheduled == 0)
            return;

        int required = scenario.Nemesis!.Events.Count(e => e.Fault == "split" && e.SplitRequired);
        IReadOnlyList<SplitOutcome> outcomes = nemesisContext?.SplitOutcomes ?? [];
        notes.Add($"split: {scheduled} scheduled, {outcomes.Count} attempted, {outcomes.Count(o => o.Ok)} committed");
        foreach (SplitOutcome o in outcomes)
        {
            if (o.Ok)
            {
                notes.Add($"  {o.Describe()}");
                continue;
            }

            if (!o.Required)
            {
                notes.Add($"  not graded (split_required: false): {o.Describe()}");
                continue;
            }

            notes.Add($"  CHECK FAILED: {o.Describe()}");
            passed = false;
        }

        int requiredRan = outcomes.Count(o => o.Required);
        if (requiredRan < required)
        {
            notes.Add($"  CHECK FAILED: split: {required - requiredRan} of {required} required split(s) never ran (see timeline.jsonl: a target that did not resolve, or a run that ended first)");
            passed = false;
        }
    }

    /// <summary>
    /// Fails a run in which a migration was left in part, on some nodes only, or against the answer of its
    /// COMMIT, and a run in which no migration committed, because such a run tested nothing.
    /// </summary>
    private void GradeMigrations(List<string> notes, ref bool passed)
    {
        int scheduled = scenario.Nemesis?.Events.Count(e => e.Fault == "migrate") ?? 0;
        if (scheduled == 0)
            return;

        IReadOnlyList<MigrationOutcome> outcomes = nemesisContext?.Migrations ?? [];
        notes.Add($"migrations: {scheduled} scheduled, {outcomes.Count} ran, {outcomes.Count(o => o.End == MigrationEnd.Committed)} committed, " +
                  $"{outcomes.Count(o => o.End == MigrationEnd.NotCommitted)} not committed, {outcomes.Count(o => o.End == MigrationEnd.Unknown)} without an answer");
        foreach (MigrationOutcome outcome in outcomes)
            notes.Add($"  {outcome.Describe()}");

        if (migrationVerify is null)
        {
            notes.Add("  CHECK FAILED: migrations: the verification did not run (the workload or seeding failed before it, or no migration ran)");
            passed = false;
            return;
        }

        notes.Add($"  verified on {migrationVerify.Nodes.Count} node(s): {migrationVerify.Whole} whole, {migrationVerify.Absent} absent" +
                  (migrationVerify.ConvergedAfterSeconds is double s ? $", converged after {s:0.0} s" : ", never converged") +
                  (migrationVerify.AcceptsSchemaChangesAfterSeconds is double a ? $", schema changes accepted after {a:0.0} s" : "") +
                  " (migration-verify.json)");
        foreach (string failure in migrationVerify.Failures)
            notes.Add($"  CHECK FAILED: migrations: {failure}");
        if (!migrationVerify.Passed)
            passed = false;

        if (outcomes.All(o => o.End != MigrationEnd.Committed))
        {
            notes.Add("  CHECK FAILED: VACUOUS: no migration committed");
            passed = false;
        }
    }

    /// <summary>Writes <c>editions-verify.json</c> and fails the run on a violation that the scenario does not tolerate, or
    /// on a coverage bound that the run did not reach.</summary>
    private void GradeEditions(string outputDir, List<string> notes, ref bool passed)
    {
        if (scenario.Editions is not { } spec)
            return;

        string? failure = editionsDriver is null ? "the driver did not run (the workload or seeding failed before it)"
            : editionsDriver.SetupError is not null ? $"the setup failed, so no migration ran: {editionsDriver.SetupError}"
            : editionsError;
        if (failure is not null)
        {
            notes.Add($"  CHECK FAILED: editions: {failure}");
            passed = false;
        }

        if (editionsDriver is null || editionsDriver.SetupError is not null)
            return;

        Caraxes.Core.Editions.EditionsResult result = editionsResult = editionsDriver.BuildResult();
        File.WriteAllText(Path.Combine(outputDir, "editions-verify.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        static string Counts<T>(Dictionary<string, T> counts) => counts.Count == 0 ? "none" : string.Join(", ", counts.Select(c => $"{c.Key} {c.Value:N0}"));

        bool ok = result.Passed(spec);
        notes.Add($"editions: {(ok ? "PASS" : "FAIL")} — {result.Migrations:N0} block(s): {result.Committed:N0} committed, {result.BlocksRolledBack:N0} rolled back on " +
                  $"purpose, {result.BlocksRefused:N0} refused, {result.UnknownCommits:N0} COMMIT(s) without an answer; {result.Completed:N0} completed, " +
                  $"{result.RolledBack:N0} rolled back, {result.Deadlines:N0} deadline(s), {result.Resumed:N0} ending(s) resumed (editions-verify.json, editions-history.jsonl)");
        notes.Add($"  editions clients: {result.WritesCommitted:N0} writes committed, {result.WritesUnknown:N0} unknown, {result.RowsChecked:N0} rows checked; reads by group: " +
                  $"{Counts(result.ReadsByGroup)}; explained refusals: {Counts(result.ExplainedRefusals)}; retryable or unknown answers: {Counts(result.TransientAnswers)}");
        notes.Add($"  editions timing: fill p50 {result.FillP50Ms} ms, max {result.FillMaxMs} ms; COMMIT p50 {result.CommitP50Ms} ms, max {result.CommitMaxMs} ms; ending p50 " +
                  $"{result.EndingP50Ms} ms, max {result.LongestEndingSeconds} s; longest write stall {result.LongestWriteStallSeconds} s ({result.LongestWriteStallAt})");
        notes.Add($"  editions faults: {result.PhaseFaults} phase fault(s), in their phase: {Counts(result.PhaseHitsByPhase)}; block codes: {Counts(result.BlockCodes)}; " +
                  $"ending codes: {Counts(result.EndingCodes)}");

        foreach (IGrouping<string, Caraxes.Core.Editions.EditionFinding> group in result.Violations.GroupBy(v => v.Class))
        {
            notes.Add($"  {(spec.Tolerate.Contains(group.Key) ? "tolerated" : "CHECK FAILED")}: editions {group.Key}: {result.ViolationCounts[group.Key]:N0} violation(s)");
            foreach (Caraxes.Core.Editions.EditionFinding violation in group.Take(5))
                notes.Add($"    {violation.At / 1000:0.0} s {violation.Lane} ({violation.Phase}): {violation.Message}");
        }

        foreach (IGrouping<string, Caraxes.Core.Editions.EditionFinding> group in result.Findings.GroupBy(f => f.Class))
        {
            notes.Add($"  editions finding {group.Key} (not graded): {result.FindingCounts[group.Key]:N0}");
            foreach (Caraxes.Core.Editions.EditionFinding finding in group.Take(3))
                notes.Add($"    {finding.At / 1000:0.0} s {finding.Lane} ({finding.Phase}): {finding.Message}");
        }

        foreach (string vacuous in result.Vacuous)
            notes.Add($"  CHECK FAILED: VACUOUS: editions: {vacuous}");
        passed &= ok;
    }

    /// <summary>
    /// Runs <see cref="Caraxes.Core.Ddl.DdlChecker"/> over the DDL history, with the resolver lines of the captured node
    /// logs, writes <c>ddl-verify.json</c>, and fails the run on a violation, a finding the scenario grades, or a coverage
    /// shortfall (VACUOUS).
    /// </summary>
    private void GradeDdl(string outputDir, List<string> notes, ref bool passed)
    {
        if (scenario.Ddl is not { } spec)
            return;

        if (ddlDriver is null)
        {
            notes.Add("  CHECK FAILED: ddl: the driver did not run (the workload or seeding failed before it)");
            passed = false;
            return;
        }

        if (ddlDriver.SetupError is not null)
        {
            notes.Add($"  CHECK FAILED: ddl: the setup failed, so no migration ran: {ddlDriver.SetupError}");
            passed = false;
            return;
        }

        int resolverLines = 0;
        if (Directory.Exists(outputDir))
            foreach (string log in Directory.GetFiles(outputDir, "node-log-*.txt"))
                resolverLines += File.ReadLines(log).Count(l => l.Contains("Resolved change set", StringComparison.Ordinal)
                                                               && l.Contains("left pending", StringComparison.Ordinal));

        Caraxes.Core.Ddl.DdlCheckResult result = Caraxes.Core.Ddl.DdlChecker.Check(ddlDriver.History.Snapshot(), spec, resolverLines);
        ddlResult = result;
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(outputDir, "ddl-verify.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));

        bool ok = result.Passed(spec);
        int migrations = result.Templates.Values.Sum(t => t.Migrations);
        notes.Add(
            $"ddl: {(ok ? "PASS" : "FAIL")} — {migrations:N0} migration(s): {result.Templates.Values.Sum(t => t.Committed):N0} committed, " +
            $"{result.Templates.Values.Sum(t => t.Aborted):N0} aborted, {result.UnknownCommits:N0} without an answer, {result.BaseMoved:N0} refused because the schema moved; " +
            $"{result.Observations:N0} observation(s) ({result.FencedObservations:N0} fenced, {result.InWindowObservations:N0} inside a COMMIT window, " +
            $"{result.ErrorObservations:N0} unread), {result.FinalObservations:N0} end-state read(s); {result.Writes:N0} constraint write(s) " +
            $"({result.WritesRefusedByConstraint:N0} refused by a constraint), {result.Autocommit:N0} autocommit statement(s), " +
            $"{result.Kills:N0} of {result.KillAttempts:N0} kill(s)" +
            (result.KillMisses > 0 ? $" ({result.KillMisses:N0} KILL(s) came after their holder ended)" : "") +
            (result.KillToCommitMedianSeconds is double k50 ? $" (next commit after a kill: median {k50:0.00} s, max {result.KillToCommitMaxSeconds:0.00} s)" : "") +
            $", {result.BranchesCreated:N0} of {result.Branches:N0} branch(es), {result.Flips} setting flip(s), " +
            $"{result.ResolverLines} resolver line(s); longest commit stall {result.LongestStallSeconds?.ToString("0.0") ?? "?"} s, " +
            $"longest wait for the DDL lock {result.LongestLockWaitSeconds?.ToString("0.0") ?? "?"} s ({result.OvertakenLockWaits:N0} wait(s) overtaken by a later transaction) " +
            "(ddl-verify.json, ddl-history.jsonl)");
        notes.Add("  ddl by template: " + string.Join("; ", result.Templates.Select(t =>
            $"{t.Key} {t.Value.Committed}/{t.Value.Migrations} committed, commit p50 {t.Value.CommitP50Ms:0} ms" +
            (t.Value.Codes.Count > 0 ? $" ({string.Join(", ", t.Value.Codes.Select(c => $"{c.Key} {c.Value}"))})" : ""))));

        foreach (IGrouping<string, Caraxes.Core.Ddl.DdlFinding> group in result.Violations.GroupBy(v => v.Class))
        {
            notes.Add($"  CHECK FAILED: ddl {group.Key}: {result.ViolationCounts[group.Key]:N0} violation(s)");
            foreach (Caraxes.Core.Ddl.DdlFinding violation in group.Take(5))
                notes.Add($"    {violation.Message}");
        }

        foreach (IGrouping<string, Caraxes.Core.Ddl.DdlFinding> group in result.Findings.GroupBy(f => f.Class))
        {
            bool graded = spec.FailsOn(group.Key);
            notes.Add($"  {(graded ? "CHECK FAILED: " : "")}ddl finding {group.Key}{(graded ? "" : " (not graded)")}: {result.FindingCounts[group.Key]:N0}");
            foreach (Caraxes.Core.Ddl.DdlFinding finding in group.Take(3))
                notes.Add($"    {finding.Message}");
        }

        foreach (string vacuous in result.Vacuous)
            notes.Add($"  CHECK FAILED: VACUOUS: ddl: {vacuous}");

        if (!ok)
            passed = false;
    }

    /// <summary>
    /// Fails a run whose <c>schema_verify</c> stage found anything, or could not run, and reads the
    /// coordinator's own evidence from the node logs: an abandoned job fails the run, and with
    /// <c>require_resume</c> a run in which no job was resumed is VACUOUS.
    /// </summary>
    private void GradeSchemaVerify(string outputDir, List<string> notes, ref bool passed)
    {
        if (scenario.SchemaVerify is null)
            return;

        if (schemaVerify is null)
        {
            notes.Add("  CHECK FAILED: schema verify: the stage did not run (the workload or seeding failed before it)");
            passed = false;
            return;
        }

        notes.Add($"schema verify: {(schemaVerify.Passed ? "PASS" : "FAIL")} on {schemaVerify.Nodes.Count} node(s)" +
                  (schemaVerify.ConvergedAfterSeconds is double s ? $", converged after {s:0.0} s" : ", never converged") +
                  " (schema-verify.json)");
        foreach (string note in schemaVerify.Notes.Where(n => !n.StartsWith("sql on ", StringComparison.Ordinal)))
            notes.Add($"  {note}");
        foreach (string failure in schemaVerify.Failures)
            notes.Add($"  CHECK FAILED: schema verify: {failure}");
        if (!schemaVerify.Passed)
            passed = false;

        if (scenario.SchemaVerify.MaxWorkloadErrors >= 0)
        {
            WorkloadErrorCounts errors = WorkloadErrorCounts.Read(Path.Combine(outputDir, "errors.json"));
            string byCode = string.Join("; ", errors.ByCode.Select(kv => $"{kv.Key} x{kv.Value.Count}: {kv.Value.Sample}"));
            if (errors.Total > scenario.SchemaVerify.MaxWorkloadErrors)
            {
                notes.Add($"  CHECK FAILED: schema verify: the server refused {errors.Total} workload operation(s) with a non-retryable code " +
                          $"(max_workload_errors {scenario.SchemaVerify.MaxWorkloadErrors}; {errors.Unattributed} more had no verdict and are not counted): {byCode}");
                passed = false;
            }
            else
            {
                notes.Add($"  workload errors: {errors.Total} refused (max {scenario.SchemaVerify.MaxWorkloadErrors}), {errors.Unattributed} without a verdict" +
                          (errors.Total > 0 ? $" — {byCode}" : ""));
            }
        }

        CoordinatorLogResult jobs = CoordinatorLogCheck.Scan(outputDir);
        if (!jobs.LogsFound)
        {
            notes.Add("  coordinator jobs: NOT CHECKED — no node logs were captured");
            if (scenario.SchemaVerify.RequireResume)
            {
                notes.Add("  CHECK FAILED: schema verify: require_resume needs the node logs");
                passed = false;
            }
            return;
        }

        notes.Add($"  coordinator jobs: {jobs.Resumed.Count} resumed, {jobs.Abandoned.Count} abandoned" +
                  (jobs.Resumed.Count > 0 ? $" — {string.Join("; ", jobs.Resumed.Take(5))}" : ""));
        foreach (string line in jobs.Abandoned)
        {
            notes.Add($"  CHECK FAILED: schema verify: a coordinator job was abandoned: {line}");
            passed = false;
        }

        if (scenario.SchemaVerify.RequireResume && jobs.Resumed.Count == 0)
        {
            notes.Add("  CHECK FAILED: VACUOUS: no node resumed a coordinator job, so no fault interrupted a schema change " +
                      "(require_resume: true); lengthen the change (more rows) or move the fault into its window");
            passed = false;
        }
    }

    /// <summary>
    /// Fails a run whose <c>backup_verify</c> stage found anything, or could not run. Every finding is
    /// a note; the restore and the rehearsal ledgers are in <c>backup-verify.json</c>.
    /// </summary>
    private void GradeBackupVerify(List<string> notes, ref bool passed)
    {
        if (scenario.BackupVerify is null)
            return;

        if (backupVerify is null)
        {
            notes.Add("  CHECK FAILED: backup verify: the stage did not run (the workload or seeding failed before it)");
            passed = false;
            return;
        }

        notes.Add(
            $"backup verify on {backupVerify.Node}: {(backupVerify.Passed ? "PASS" : "FAIL")} — {backupVerify.BackupsDuringRun} backup(s) taken during the run, " +
            $"{backupVerify.BackupErrorsDuringRun} failed, chain of {backupVerify.Chain.Count}, " +
            (backupVerify.Restore is null ? "not restored" : $"restored {backupVerify.Restore.EntriesApplied:N0} replayed entries") + ", " +
            (backupVerify.Booted ? $"rehearsal booted and {backupVerify.RestoredLedgers.Count} node(s) read back" : "no rehearsal") +
            (backupVerify.JoinedNodes.Count > 0 ? $", {backupVerify.JoinedNodes.Count} joined node(s) read back" : "") +
            " (backup-verify.json)");
        foreach (string note in backupVerify.Notes)
            notes.Add($"  {note}");
        foreach (string failure in backupVerify.Failures)
            notes.Add($"  CHECK FAILED: backup verify: {failure}");

        if (!backupVerify.Passed)
            passed = false;
    }

    /// <summary>
    /// Grades an Elle run: the evidence line (committed transactions, rate, keys, wire mode), the
    /// vacuous-run floor, the predicate shape's intra-transaction count rule, the real-time rule of the
    /// final state, and Elle's own verdict. Reconciliation only proves the seeded dataset was left alone
    /// and the shape's own table ended consistent; the isolation verdict is Elle's, so a check that did
    /// not run, did not finish, or found a cycle each fail the scenario unless <c>elle.gated</c> is off.
    /// Returns the facts for the verdict record, or null when the workload wrote none.
    /// </summary>
    private ElleFacts? GradeElle(string outputDir, ReconciliationSummary? reconciliation, List<string> notes, ref bool passed)
    {
        if (!scenario.Workload.IsElleKind)
            return null;

        string model = ElleSpec.ModelFor(scenario.Workload.Kind);
        string models = scenario.Elle.EffectiveConsistencyModels(scenario.EffectiveIsolation);
        ElleFacts? facts = WorkloadArtifacts.ReadElleFacts(outputDir);

        // The per-arm evidence, said in every case: a verdict with no count behind it is not evidence.
        if (facts is null)
            notes.Add("elle evidence: NONE — the workload wrote no elle.json, so this run has no committed-transaction count");
        else
            notes.Add(
                $"elle evidence: {facts.Ok:N0} committed txns ({facts.OkPerSecond:N0}/s over {facts.MeasuredSeconds:N0}s), " +
                $"{facts.Fail:N0} failed, {facts.Info:N0} unresolved, {facts.OpenAtClose:N0} open at close; " +
                $"{(facts.GroupsUsed > 0 ? $"{facts.GroupsUsed:N0} groups / " : "")}{facts.KeysUsed:N0} keys; " +
                $"{model} via {(string.IsNullOrEmpty(facts.TxnMode) ? "explicit" : facts.TxnMode)} transactions, " +
                $"{facts.KeyDistribution} keys, {facts.Isolation}/{facts.Locking}");

        if (scenario.Checks.MinCommittedTxns > 0)
        {
            long ok = facts?.Ok ?? 0;
            if (ok < scenario.Checks.MinCommittedTxns)
            {
                notes.Add(
                    $"  CHECK FAILED: VACUOUS — {ok:N0} committed transaction(s), under the checks.min_committed_txns floor of " +
                    $"{scenario.Checks.MinCommittedTxns:N0}; the history is too short to be the evidence this arm claims");
                passed = false;
            }
            else
            {
                notes.Add($"committed transactions: {ok:N0}, at or over the {scenario.Checks.MinCommittedTxns:N0} floor");
            }
        }

        // A predicate group read runs COUNT(*) beside its SELECT in one transaction. One snapshot per
        // transaction (serializable) must give equal answers; one snapshot per statement (read
        // committed) may not, and the count is then a measurement of how often the two differed.
        if (facts is { CountMismatches: > 0 })
        {
            string finding =
                $"{facts.CountMismatches:N0} of {facts.GroupReadsWithCount:N0} group read(s) saw a COUNT(*) that disagreed with the rows " +
                "the same transaction selected";
            if (scenario.EffectiveIsolation == "serializable")
                GradeElleFinding(notes, ref passed, finding + " — an intra-transaction inconsistency under serializable isolation");
            else
                notes.Add($"{finding} — allowed at read committed, where each statement reads its own snapshot");
        }

        // A final value that an acknowledged write started after is a real-time order violation of the
        // end state. Serializability permits it; a strict-serializable arm is the one that forbids it.
        if (reconciliation?.Elle is { RealtimeStaleFinals: > 0 } quiescent && models.Contains("strict-serializable"))
            GradeElleFinding(notes, ref passed,
                $"{quiescent.RealtimeStaleFinals:N0} key(s) ended on a value that a later-started acknowledged write should have replaced " +
                "— a real-time order violation of the final state under the strict-serializable claim");

        if (!scenario.Elle.Enabled)
        {
            notes.Add($"elle: NOT RUN (elle.enabled: false) — this {scenario.Workload.Kind} run has no isolation verdict");
            return facts;
        }

        if (elleResult is null)
        {
            GradeElleFinding(notes, ref passed, "elle: the check did not run");
            return facts;
        }

        if (elleResult.Passed)
        {
            notes.Add($"elle: PASS — history is {models} ({model}, see elle-result.json)");
            return facts;
        }

        if (elleResult.Error is string error)
            GradeElleFinding(notes, ref passed, $"elle: no verdict — {error}");
        else if (elleResult.Valid == "false")
            GradeElleFinding(notes, ref passed,
                $"elle: history is NOT {models}; anomalies: {string.Join(", ", elleResult.AnomalyTypes)}" +
                (elleResult.NotModels.Count > 0 ? $"; not {string.Join(", ", elleResult.NotModels)}" : "") +
                " (explanations under run/elle/)");
        else
            GradeElleFinding(notes, ref passed,
                $"elle: verdict '{elleResult.Valid}' — the search did not finish, so {models} is unproven; " +
                "raise elle.cycle_search_timeout_ms or elle.heap_mb");
        return facts;
    }

    /// <summary>An Elle finding fails the run, or is recorded as a measurement when the arm's claim is
    /// not made (<c>elle.gated: false</c>). The prefix differs so a report can tell the two apart.</summary>
    private void GradeElleFinding(List<string> notes, ref bool passed, string finding)
    {
        if (scenario.Elle.Gated)
        {
            notes.Add($"  CHECK FAILED: {finding}");
            passed = false;
        }
        else
        {
            notes.Add($"  MEASURED, NOT GATED: {finding}");
        }
    }

    /// <summary>
    /// Fails the run when the host was suspended while it was in progress.
    ///
    /// <para>Unconditional, unlike every other check here: this is not a judgement about measurement
    /// quality that a scenario might reasonably waive, it is the observation that the artifact does
    /// not describe a real interval. A correctness scenario survives a suspend in its invariants but
    /// not in its recovery timings, and neither kind of run should be quoted from afterwards.</para>
    /// </summary>
    private void GradeSuspend(List<string> notes, ref bool passed)
    {
        if (suspendDetector is null)
            return;

        if (SuspendDetector.Describe(suspendDetector.Suspended, suspendDetector.Wall) is not string failure)
            return;

        notes.Add($"  CHECK FAILED: {failure}");
        passed = false;
    }

    /// <summary>
    /// Fails the run when the host was busy <b>before it started</b> and the scenario asked for a
    /// quiet machine. Off by default: a reliability scenario still answers its question on a loaded
    /// box, and only a capacity claim depends on the machine being idle.
    ///
    /// <para><b>It grades the ambient sample, never a reading taken after the run.</b> A load average
    /// measured once the workload has finished is dominated by the cluster and the generator this run
    /// itself started, so grading it would fail a scenario precisely for succeeding at loading the
    /// machine — and would do so more often the higher the concurrency, which is the opposite of what
    /// a capacity guard is for. That is not hypothetical: <c>accounts-2k-w128</c> and
    /// <c>accounts-2k-w256</c> (2026-09-01) were failed at load 10.15 and 10.83 on 16 cores after
    /// starting from ambient 3.13 and 3.72, with exact reconciliation, zero failures and the highest
    /// throughput ever measured on the host. The fsync A/B pair <c>k154p3</c> was depressed the same
    /// way, its note recording load rising "3.54 → 5.37 <em>during</em> the run".</para>
    ///
    /// <para>The end-of-run reading is still taken and reported, because how much load a run creates
    /// is worth seeing — but a load average cannot separate this run's own work from a competitor's,
    /// so only the pre-run sample can carry a verdict.</para>
    /// </summary>
    private void GradeHostLoad(List<string> notes, ref bool passed)
    {
        HostLoadSample? after = HostLoad.Read();
        if (after is not null)
            notes.Add(
                $"host load after the run: {after.One:N2} over {after.ProcessorCount} core(s) " +
                "(includes this run's own cluster and generator; not graded)");

        if (!scenario.Checks.RequireQuietHost)
            return;

        if (HostLoad.GradeAmbient(ambientHostLoad) is not string failure)
            return;

        notes.Add($"  CHECK FAILED: {failure}");
        passed = false;
    }

    /// <summary>
    /// Records what the cluster said it was: the build and durability fingerprint, and any node that
    /// could not be asked or answered that it was not ready.
    ///
    /// <para>The fingerprint is the note that matters most in a retained artifact. A throughput number
    /// with no record of the build that produced it can never be compared against another run, and the
    /// most common way two "identical" runs differ is a dependency version nobody changed on
    /// purpose.</para>
    /// </summary>
    private void GradeClusterFacts(string outputDir, List<string> notes, ref bool passed)
    {
        ClusterFactsSummary? facts = WorkloadArtifacts.ReadClusterFacts(outputDir);

        if (facts is null)
        {
            string message = scenario.Workload.ClusterFacts
                ? "no cluster-facts.json produced; this run cannot say which build or durability settings it measured"
                : "cluster facts not captured (workload.cluster_facts: false)";
            notes.Add(message);

            if (scenario.Checks.RequireClusterFacts)
            {
                notes.Add("  CHECK FAILED: checks.require_cluster_facts is on and no cluster facts were captured");
                passed = false;
            }
            return;
        }

        notes.Add($"cluster fingerprint: {facts.DurabilityFingerprint} " +
                  $"({string.Join(", ", Versions(facts))})");

        // Node readiness at capture time is graded only for a fault-free run. Under a nemesis a node
        // is legitimately down or still restarting when the facts are taken, and failing the run for
        // that grades the fault injection rather than the cluster. A chaos run that lost no data would
        // otherwise be reported as a failure — which is exactly what happened on fault seed 17.
        bool faultFree = scenario.Nemesis is null;
        List<string> unhealthy = facts.Nodes.Where(n => n.Ready != true).Select(n => n.Node).ToList();
        if (unhealthy.Count > 0)
        {
            notes.Add($"node(s) not reporting ready when facts were captured: {string.Join(", ", unhealthy)}" +
                      (faultFree ? "" : " (expected under an injected fault; not graded)"));
            if (scenario.Checks.RequireClusterFacts && faultFree)
            {
                notes.Add("  CHECK FAILED: checks.require_cluster_facts is on and a node did not report ready");
                passed = false;
            }
        }

        foreach (ClusterFactsNode node in facts.Nodes)
        {
            foreach (string error in node.Errors)
                notes.Add($"  node '{node.Node}' could not answer {error}");
        }
        foreach (string error in facts.Errors)
            notes.Add($"  cluster fact capture: {error}");

        // Same reasoning: under a fault, a node that cannot answer a probe is the fault working. What
        // the check must still guarantee in both cases is that the run knows WHICH BUILD it measured,
        // which the fingerprint carries as long as any node answered.
        bool incomplete = facts.Nodes.Any(n => n.Errors.Count > 0) || facts.Errors.Count > 0;
        if (incomplete && scenario.Checks.RequireClusterFacts && faultFree)
        {
            notes.Add("  CHECK FAILED: checks.require_cluster_facts is on and part of the capture did not answer");
            passed = false;
        }

        if (scenario.Checks.RequireClusterFacts && facts.Nodes.All(n => n.Components.Count == 0))
        {
            notes.Add("  CHECK FAILED: checks.require_cluster_facts is on and no node reported its build");
            passed = false;
        }
    }

    /// <summary>
    /// One line for the load generator's own headroom, and a failure when a capacity scenario asked
    /// for it. A generator that ran out of CPU or sat at its in-flight cap produces a flat curve that
    /// reads exactly like a saturated cluster.
    /// </summary>
    private void GradeClientHeadroom(string outputDir, List<string> notes, ref bool passed)
    {
        ClientResourcesSummary? client = WorkloadArtifacts.ReadClientResources(outputDir);

        if (client is null)
        {
            notes.Add("no client-resources.json produced; the load generator's own headroom is unknown");
            if (scenario.Checks.RequireClientHeadroom)
            {
                notes.Add("  CHECK FAILED: checks.require_client_headroom is on and the generator was not measured");
                passed = false;
            }
            return;
        }

        notes.Add($"client headroom: {(client.HeadroomAvailable ? "OK" : "SUSPECT")} " +
                  $"(CPU {client.CpuUtilization:P0} of {client.ProcessorCount} core(s), " +
                  $"{client.AllocatedMbPerSecond:N0} MB/s allocated, {DescribePoolQueue(client)})");

        foreach (string warning in client.Warnings)
            notes.Add($"  generator warning: {warning}");

        if (!client.HeadroomAvailable && scenario.Checks.RequireClientHeadroom)
        {
            notes.Add("  CHECK FAILED: checks.require_client_headroom is on and the generator may have been the limiter");
            passed = false;
        }
    }

    /// <summary>The thread-pool backlog as the rule judges it: the sustained figures when the workload
    /// build measured them, and the single-sample peak alone (so marked) when it did not.</summary>
    private static string DescribePoolQueue(ClientResourcesSummary client)
    {
        if (client.ThreadPoolQueueP95 is double p95 && client.ThreadPoolBacklogSeconds is double longest)
            return $"pool queue p95 {p95:N0}, longest backlog {longest:N0} s, peak {client.PeakThreadPoolQueue}";

        return $"peak pool queue {client.PeakThreadPoolQueue} (single sample; workload build predates the sustained-backlog rule)";
    }

    /// <summary>The engine versions worth naming in a one-line note: the storage and consensus
    /// libraries, whose change explains a throughput difference that no scenario file records.</summary>
    private static IEnumerable<string> Versions(ClusterFactsSummary facts)
    {
        ClusterFactsNode? node = facts.Nodes.FirstOrDefault();
        if (node is null)
            return ["no node answered"];

        List<string> parts = [];
        if (node.Server is not null)
            parts.Add($"server {node.Server}");
        foreach (ClusterFactsComponent component in node.Components)
        {
            if (component.Name is "Kahuna.Core" or "Kommander" or "Nixie")
                parts.Add($"{component.Name} {component.Version}");
        }
        return parts.Count > 0 ? parts : ["no versions reported"];
    }

    /// <summary>
    /// Records one finding of a recovery rule. It fails the run only when <see cref="ChecksSpec.GradeRecovery"/> is on;
    /// otherwise it is reported as not graded, so the evidence stays in the verdict. Returns false when the run failed.
    /// </summary>
    public static bool GradeRecoveryFinding(ChecksSpec checks, List<string> notes, string finding)
    {
        if (!checks.GradeRecovery)
        {
            notes.Add($"  NOT GRADED: {finding} (recovery is not graded in this run)");
            return true;
        }

        notes.Add($"  CHECK FAILED: {finding}");
        return false;
    }

    private Verdict.FaultAnalysis? RunFaultCorrelation(string outputDir, List<string> notes, ref bool passed)
    {
        IntervalSeries? series = IntervalSeries.Load(outputDir);
        IReadOnlyList<FaultWindow> windows = FaultTimeline.Parse(Path.Combine(runDir, "timeline.jsonl"));

        if (series is null || windows.Count == 0)
        {
            notes.Add("fault correlation skipped (no interval series or no fault windows to correlate)");
            return null;
        }

        ChecksSpec checks = scenario.Checks;
        FaultAnalysis analysis = FaultCorrelator.Analyze(series, windows, checks.MinRecoveredThroughputFraction, hostIoSamples);

        notes.Add(
            $"fault impact: baseline error {analysis.BaselineErrorRate:P1} / write-p99 {analysis.BaselineWriteP99Ms:N0}ms; " +
            $"in-fault error {analysis.InFaultErrorRate:P1} / write-p99 {analysis.InFaultWriteP99Ms:N0}ms " +
            $"({analysis.LatencyInflation:N1}x); max recovery {analysis.MaxRecoverySeconds:N1}s");

        foreach (WindowImpact w in analysis.Windows)
        {
            string recovery = !w.Healed
                ? "not healed (still active at run end)"
                : w.Recovered ? $"recovered in {w.RecoverySeconds:N1}s" : "NOT recovered before run end";
            string throughput = $"throughput {w.InWindowThroughput:N0} ops/s in window (pre-fault {w.PreFaultThroughput:N0})";
            if (checks.MinRecoveredThroughputFraction > 0 && w.Healed)
                throughput += w.ThroughputRecovered
                    ? $", back to {checks.MinRecoveredThroughputFraction:P0} in {w.ThroughputRecoverySeconds:N1}s" +
                      (w.ThroughputHeld
                          ? $" and held (post median {w.PostRecoveryMedianThroughput:N0}, longest dip {w.LongestPostRecoveryDipSeconds}s)"
                          : $" but NOT held (post median {w.PostRecoveryMedianThroughput:N0}, longest dip {w.LongestPostRecoveryDipSeconds}s)")
                    : $", NEVER back to {checks.MinRecoveredThroughputFraction:P0} before run end";
            // The device the bar was set on against the device the tail ran on. A tail measured across
            // a regime move is not a measurement of the recovery, so the two throughput rules below are
            // reported as inadmissible for that window rather than failed (run lk11, 2026-09-15).
            string device = w.Device is null
                ? ""
                : $"; host device {w.Device.Describe()}" + (w.Device.Moved ? " — REGIME MOVED during the tail" : "");
            if (w.Device?.Moved != true && w.DipDevice?.Moved == true)
                device += $"; over {w.DipDevice.Span} {w.DipDevice.Describe()} — REGIME MOVED during the dip";
            if (w.Device?.Moved != true && w.RecoveryDevice?.Moved == true)
                device += $"; over {w.RecoveryDevice.Span} {w.RecoveryDevice.Describe()} — REGIME MOVED during the recovery";
            if (w.Device?.PreFaultSlow == true)
                device += " — SLOW REGIME before the fault";
            bool regimeMoved = w.Device?.Moved == true;
            string share = w.PreFaultThroughput > 0 ? $" ({w.InWindowThroughput / w.PreFaultThroughput:P0} of pre-fault)" : "";
            notes.Add($"  fault {w.Label}: peak error {w.PeakErrorRate:P0}, {w.FailedDuringWindow:N0} failed, {recovery}; {throughput}{share}{device}");

            // Healed windows only: an unhealed fault's window runs to the end of the series, and a node
            // lost for good is allowed to cost capacity for the rest of the run; the floor is for an
            // operation that ends (a backup, a transfer, a join), not for a smaller cluster.
            if (checks.MinThroughputUnderFaultFraction > 0 && w.Healed && w.PreFaultThroughput > 0
                && w.InWindowThroughput < checks.MinThroughputUnderFaultFraction * w.PreFaultThroughput)
            {
                string finding =
                    $"fault {w.Label} cut throughput to {w.InWindowThroughput:N0} ops/s inside its window, " +
                    $"{w.InWindowThroughput / w.PreFaultThroughput:P0} of the pre-fault {w.PreFaultThroughput:N0}, under the {checks.MinThroughputUnderFaultFraction:P0} floor";
                if (w.Device?.PreFaultSlow == true)
                    notes.Add($"  INADMISSIBLE: {finding} — but the bar was set on the host device's slow regime ({w.Device.DescribePre()}); the window is not judged");
                else
                    passed = GradeRecoveryFinding(checks, notes, finding) && passed;
            }

            if (checks.RequireProgressUnderFault && !w.WorkloadProgressed)
            {
                notes.Add($"  CHECK FAILED: fault {w.Label} caused a total outage (0 ops completed during the window)");
                passed = false;
            }

            if (checks.RequireRecovery && w.Healed && !w.Recovered)
                passed = GradeRecoveryFinding(checks, notes, $"fault {w.Label} never recovered before the run ended") && passed;

            if (w.Healed && w.Recovered && w.RecoverySeconds > checks.MaxRecoverySeconds)
                passed = GradeRecoveryFinding(checks, notes,
                    $"fault {w.Label} recovered in {w.RecoverySeconds:N1}s, over the {checks.MaxRecoverySeconds:N0}s limit") && passed;

            if (checks.MinRecoveredThroughputFraction > 0 && w.Healed && checks.RequireRecovery && !w.ThroughputRecovered)
            {
                string finding =
                    $"fault {w.Label} never regained {checks.MinRecoveredThroughputFraction:P0} of its pre-fault " +
                    $"throughput ({w.PreFaultThroughput:N0} ops/s) before the run ended";
                if (regimeMoved)
                    notes.Add($"  INADMISSIBLE: {finding} — but the host device left its regime after the heal ({w.Device!.Describe()}); this window does not measure the recovery and is not judged");
                else
                    passed = GradeRecoveryFinding(checks, notes, finding) && passed;
            }

            if (checks.MinRecoveredThroughputFraction > 0 && w.Healed && w.ThroughputRecovered && !w.ThroughputHeld)
            {
                string finding =
                    $"fault {w.Label} regained {checks.MinRecoveredThroughputFraction:P0} of its pre-fault throughput " +
                    $"but did not hold it: post-recovery median {w.PostRecoveryMedianThroughput:N0} ops/s (pre-fault {w.PreFaultThroughput:N0}), " +
                    $"longest dip below the bar {w.LongestPostRecoveryDipSeconds}s, on clean seconds before the next fault or the run's end";
                if (w.HeldRuleInadmissible)
                    notes.Add($"  INADMISSIBLE: {finding} — but {w.HeldRuleVoidReason}; the held rule is not judged on this window");
                else
                    passed = GradeRecoveryFinding(checks, notes, finding) && passed;
            }

            if (checks.MinRecoveredThroughputFraction > 0 && w.Healed && w.ThroughputRecovered
                && w.ThroughputRecoverySeconds > checks.MaxRecoverySeconds)
            {
                string finding =
                    $"fault {w.Label} took {w.ThroughputRecoverySeconds:N1}s to regain " +
                    $"{checks.MinRecoveredThroughputFraction:P0} of its pre-fault throughput, over the {checks.MaxRecoverySeconds:N0}s limit";
                if (w.RegainRuleInadmissible)
                    notes.Add($"  INADMISSIBLE: {finding} — but {w.RegainRuleVoidReason}; the regain-time rule is not judged on this window");
                else
                    passed = GradeRecoveryFinding(checks, notes, finding) && passed;
            }
        }

        return analysis;
    }

    /// <summary>
    /// Grades the node-health probe series against the fault timeline. An outage no fault explains
    /// fails the run: this is the guard against the dead-but-<c>Up</c> case, where a node process
    /// aborts, its container keeps reporting <c>Up</c>, and every other check still reads green.
    /// A missing series (an old run directory, or the monitor itself failed) is reported as a
    /// note, never silently treated as healthy.
    /// </summary>
    private void GradeNodeHealth(List<string> notes, ref bool passed)
    {
        string healthPath = Path.Combine(runDir, "node-health.csv");
        if (!File.Exists(healthPath))
        {
            notes.Add("node health: no node-health.csv produced; node liveness is UNVERIFIED for this run");
            return;
        }

        IReadOnlyList<FaultWindow> windows = FaultTimeline.Parse(Path.Combine(runDir, "timeline.jsonl"));
        IReadOnlyList<NodeOutage> outages =
            NodeHealthAnalysis.Analyze(
                healthPath, windows, scenario.Checks.MaxRecoverySeconds, HttpProbes.DefaultTimeout.TotalSeconds);

        if (outages.Count == 0)
        {
            notes.Add("node health: every node answered /ping at every sample");
            return;
        }

        foreach (NodeOutage outage in outages)
        {
            double seconds = (outage.EndUtc - outage.StartUtc).TotalSeconds;
            if (outage.Excused)
            {
                notes.Add(
                    $"node health: {outage.Node} unreachable {outage.StartUtc:HH:mm:ss}–{outage.EndUtc:HH:mm:ss}Z " +
                    $"({outage.Samples} sample(s)) — explained by an active fault or too short to grade");
                continue;
            }

            notes.Add(
                $"  CHECK FAILED: node {outage.Node} stopped answering /ping from {outage.StartUtc:HH:mm:ss}Z " +
                $"for {seconds:N0}+ s ({outage.Samples} samples) with no fault active — the node died on its own");
            passed = false;
        }
    }

    private void WriteAnalysisReport(FaultAnalysis analysis)
    {
        System.Text.StringBuilder sb = new();
        sb.AppendLine($"# Fault analysis — {scenario.Name}");
        sb.AppendLine();
        sb.AppendLine($"- Baseline (clean seconds): error rate {analysis.BaselineErrorRate:P2}, write p99 {analysis.BaselineWriteP99Ms:N1} ms");
        sb.AppendLine($"- In-fault: error rate {analysis.InFaultErrorRate:P2}, write p99 {analysis.InFaultWriteP99Ms:N1} ms ({analysis.LatencyInflation:N1}x baseline)");
        sb.AppendLine($"- Max recovery time: {analysis.MaxRecoverySeconds:N1} s; all healed faults recovered: {(analysis.AllHealedFaultsRecovered ? "yes" : "no")}");
        sb.AppendLine();
        sb.AppendLine("| fault | healed | window (s) | peak error | failed | progressed | recovery (s) | pre-fault ops/s | in-window ops/s | throughput back (s) | held | host device pre→post |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (WindowImpact w in analysis.Windows)
        {
            string throughputBack = !w.Healed ? "—" : w.ThroughputRecovered
                ? (w.ThroughputRecoverySeconds is null ? "n/a" : $"{w.ThroughputRecoverySeconds:N1}")
                : "not regained";
            string recovery = !w.Healed ? "—" : w.Recovered ? $"{w.RecoverySeconds:N1}" : "not recovered";
            string held = !w.Healed || !w.ThroughputRecovered ? "—" : w.ThroughputHeld ? "yes" : w.HeldRuleInadmissible ? "inadmissible" : "NO";
            string device = w.Device is null ? "n/a" : w.Device.Describe() + (w.Device.Moved ? " (moved)" : "");
            if (w.Device?.Moved != true && w.DipDevice?.Moved == true)
                device += $"; {w.DipDevice.DescribeSpan()} (moved)";
            if (w.Device?.PreFaultSlow == true)
                device += " (slow before the fault)";
            sb.AppendLine($"| {w.Label} | {(w.Healed ? "yes" : "no")} | {w.DurationSeconds:N1} | {w.PeakErrorRate:P0} | {w.FailedDuringWindow:N0} | {(w.WorkloadProgressed ? "yes" : "NO")} | {recovery} | {w.PreFaultThroughput:N0} | {w.InWindowThroughput:N0} | {throughputBack} | {held} | {device} |");
        }

        File.WriteAllText(Path.Combine(runDir, "analysis.md"), sb.ToString());
    }

    private ScenarioVerdict Finalize(ScenarioVerdict verdict, WorkloadInvocation? init, WorkloadInvocation? run)
    {
        WriteManifest(verdict, init, run);
        PrintVerdict(verdict);
        return verdict;
    }

    private void WriteManifest(ScenarioVerdict verdict, WorkloadInvocation? init, WorkloadInvocation? run)
    {
        var manifest = new
        {
            scenario = scenario.Name,
            cluster = new
            {
                scenario.Cluster.Name,
                scenario.Cluster.Nodes,
                scenario.Cluster.Partitions,
                scenario.Cluster.ReplicationFactor,
                scenario.Cluster.PlacementRebalancer,
                scenario.Cluster.LeaderBalancer,
                locking = scenario.EffectiveLocking,
                isolation = scenario.EffectiveIsolation,
            },
            workload = new
            {
                scenario.Workload.Database,
                scenario.Workload.Mode,
                scenario.Workload.Rows,
                scenario.Workload.Duration,
                scenario.Workload.Warmup,
                scenario.Workload.Workers,
                scenario.Workload.TargetOps,
                scenario.Workload.ReadPercent,
                scenario.Workload.WritePercent,
                scenario.Workload.ExpectFaults,
            },
            nemesis = scenario.Nemesis is null
                ? null
                : new
                {
                    scenario.Nemesis.Seed,
                    mode = scenario.Nemesis.Random is not null ? "random" : "events",
                    eventCount = scenario.Nemesis.Events.Count,
                },
            tpch = scenario.Workload.Kind == "tpch"
                ? WorkloadArtifacts.ReadTpch(Path.Combine(runDir, "artifacts", "run"))
                : null,
            tpcc = scenario.Workload.Kind == "tpcc"
                ? WorkloadArtifacts.ReadTpcc(Path.Combine(runDir, "artifacts", "run"))
                : null,
            ddl = ddlResult is null
                ? null
                : new
                {
                    passed = scenario.Ddl is not null && ddlResult.Passed(scenario.Ddl),
                    migrations = ddlResult.Templates.Values.Sum(t => t.Migrations),
                    committed = ddlResult.Templates.Values.Sum(t => t.Committed),
                    unknownCommits = ddlResult.UnknownCommits,
                    baseMoved = ddlResult.BaseMoved,
                    observations = ddlResult.Observations,
                    inWindowObservations = ddlResult.InWindowObservations,
                    violations = ddlResult.ViolationCounts,
                    findings = ddlResult.FindingCounts,
                    vacuous = ddlResult.Vacuous,
                    longestStallSeconds = ddlResult.LongestStallSeconds,
                },
            editions = editionsResult is null
                ? null
                : new
                {
                    passed = scenario.Editions is not null && editionsError is null && editionsResult.Passed(scenario.Editions),
                    migrations = editionsResult.Migrations,
                    committed = editionsResult.Committed,
                    completed = editionsResult.Completed,
                    rolledBack = editionsResult.RolledBack,
                    unknownCommits = editionsResult.UnknownCommits,
                    resumed = editionsResult.Resumed,
                    phaseHits = editionsResult.PhaseHitsByPhase,
                    violations = editionsResult.ViolationCounts,
                    findings = editionsResult.FindingCounts,
                    vacuous = editionsResult.Vacuous,
                    longestWriteStallSeconds = editionsResult.LongestWriteStallSeconds,
                },
            camusdbGitCommit = TryGitCommit(scenario.Cluster.EffectiveCamusdbRepo),
            initExitCode = init?.ExitCode,
            runExitCode = run?.ExitCode,
            verdict = new
            {
                verdict.Passed,
                verdict.SummaryValid,
                verdict.ReconciliationPassed,
                verdict.Notes,
            },
            analysis = verdict.Analysis is null
                ? null
                : new
                {
                    verdict.Analysis.BaselineErrorRate,
                    verdict.Analysis.InFaultErrorRate,
                    verdict.Analysis.BaselineWriteP99Ms,
                    verdict.Analysis.InFaultWriteP99Ms,
                    verdict.Analysis.LatencyInflation,
                    verdict.Analysis.MaxRecoverySeconds,
                    verdict.Analysis.AllHealedFaultsRecovered,
                    windows = verdict.Analysis.Windows,
                },
        };

        File.WriteAllText(
            Path.Combine(runDir, "scenario.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? TryGitCommit(string repo)
    {
        try
        {
            ProcessResult result = ProcessRunner
                .RunAsync("git", ["-C", repo, "rev-parse", "--short", "HEAD"]).GetAwaiter().GetResult();
            return result.Success ? result.StdOut.Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void PrintVerdict(ScenarioVerdict verdict)
    {
        Console.WriteLine();
        Console.WriteLine($"scenario verdict: {(verdict.Passed ? "PASS" : "FAIL")}");
        Console.WriteLine($"  workload exit: {verdict.WorkloadExitCode}  summary valid: {verdict.SummaryValid}  reconciliation: {(verdict.ReconciliationPassed ? "passed" : "failed")}");
        foreach (string note in verdict.Notes)
            Console.WriteLine($"  - {note}");
        Console.WriteLine($"  artifacts: {verdict.RunDirectory}");
    }
}
