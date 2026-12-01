/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Cluster;
using Caraxes.Core.LeaderBalance;
using Caraxes.Core.Scenario;
using Caraxes.Core.Workload;

namespace Caraxes.Tests;

/// <summary>
/// Covers the evidence a scenario tells the workload to collect. The argument construction decides
/// what a finished run can be asked afterwards — whether one leader carried the writes, and which
/// build produced the number — so it is checked directly rather than through a docker invocation.
/// </summary>
[TestFixture]
public sealed class WorkloadEvidenceTests
{
    private const string Minimal = """
        name: s
        cluster:
          name: c
          nodes: 3
        workload:
          rows: 5000
        """;

    private static WorkloadRunPlan Plan(string yml)
    {
        ScenarioSpec scenario = ScenarioSpecReader.Read(yml);
        ClusterPlan plan = ClusterPlan.FromSpec(scenario.Cluster);
        return WorkloadRunner.BuildRunArgs(plan, scenario, "run");
    }

    private static string? ValueAfter(IReadOnlyList<string> args, string flag)
    {
        int index = args.ToList().IndexOf(flag);
        return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
    }

    [Test]
    public void DrivesTheEndpointPoolByDefault()
    {
        WorkloadRunPlan plan = Plan(Minimal);

        Assert.That(ValueAfter(plan.Args, "--endpoint"),
            Is.EqualTo("https://camus1:5096,https://camus2:5096,https://camus3:5096"));
        Assert.That(plan.Notes.Any(n => n.Contains("gateway")), Is.False,
            "the pool is the standard posture and needs no announcement");
    }

    [Test]
    public void PassesNoRoutingFlagsUnlessTheScenarioAsksForThem()
    {
        // Every measurement taken before client routing existed ran with the driver's own default. A
        // harness that started passing a mode of its own would silently re-label all of them.
        WorkloadRunPlan plan = Plan(Minimal);

        Assert.That(plan.Args, Does.Not.Contain("--routing-mode"));
        Assert.That(plan.Args, Does.Not.Contain("--routing-nodes"));
    }

    [Test]
    public void PassesConnectionOptionsOnlyWhenTheScenarioSetsThem()
    {
        // A client with different batching is a different client, so the flag is never implied.
        Assert.That(Plan(Minimal).Args, Does.Not.Contain("--connection-options"));

        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
            workload:
              rows: 5000
              connection_options: "CoalescingDelay=0"
            """);

        Assert.That(ValueAfter(plan.Args, "--connection-options"), Is.EqualTo("CoalescingDelay=0"));
        Assert.That(plan.Notes.Any(n => n.Contains("CoalescingDelay=0")), Is.True, "the arm announces its client");
    }

    [Test]
    public void PassesThePipelineFlagOnlyWhenTheScenarioSetsIt()
    {
        // A pipelined client is a different client, so the flag is never implied.
        Assert.That(Plan(Minimal).Args, Does.Not.Contain("--pipeline"));

        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
            workload:
              rows: 5000
              pipeline: true
            """);

        Assert.That(plan.Args, Does.Contain("--pipeline"));
        Assert.That(plan.Notes.Any(n => n.Contains("pipelined")), Is.True, "the arm announces its client");
    }

    [Test]
    public void ReadsTheWorkloadContainerEnvironment()
    {
        Assert.That(ScenarioSpecReader.Read(Minimal).Workload.Env, Is.Empty);

        ScenarioSpec spec = ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
            workload:
              rows: 5000
              env:
                DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS: "1"
            """);

        Assert.That(spec.Workload.Env, Is.EqualTo(new Dictionary<string, string>
        {
            ["DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS"] = "1",
        }));
    }

    [Test]
    public void PassesTheRoundTripProfileFlagOnlyWhenTheScenarioSetsIt()
    {
        // An older workload rejects the flag, so it is never implied.
        Assert.That(Plan(Minimal).Args, Does.Not.Contain("--client-round-trip-profile"));

        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
            workload:
              rows: 5000
              client_round_trip_profile: true
            """);

        Assert.That(plan.Args, Does.Contain("--client-round-trip-profile"));
        Assert.That(plan.Notes.Any(n => n.Contains("round-trip profile")), Is.True, "the arm announces the extra measurements");
    }

    [Test]
    public void PassesTheScanProbeOnlyWhenTheScenarioAsksForIt()
    {
        // The probe is part of the run's verdict (a short COUNT fails validity), so an arm that runs it
        // must say so; the default stays off, which is the workload's own default.
        Assert.That(Plan(Minimal).Args, Does.Not.Contain("--scan-probe-interval"));

        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
            workload:
              rows: 5000
              scan_probe_interval: 5s
              scan_probe_timeout: 90
            """);

        Assert.That(ValueAfter(plan.Args, "--scan-probe-interval"), Is.EqualTo("5s"));
        Assert.That(ValueAfter(plan.Args, "--scan-probe-timeout"), Is.EqualTo("90"));
    }

    [Test]
    public void SuppliesTheRoutingTrustMapItselfWhenAModeIsSet()
    {
        // The trust map is the routing authority: a client ignores advice naming an identity outside it.
        // So a map that is subtly wrong does not fail the run — it silently disables routing and makes a
        // routing arm measure the control arm. The key must be the Raft endpoint, because that is what
        // the server puts in its advice (StatementRoutingResolver fills PreferredNodeId from the
        // placement span's LeaderEndpoint); the value must be a pool member, because the client only
        // dials addresses the operator listed.
        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
              nodes: 3
            workload:
              rows: 5000
              routing_mode: learned
            """);

        Assert.That(ValueAfter(plan.Args, "--routing-mode"), Is.EqualTo("learned"));

        string? map = ValueAfter(plan.Args, "--routing-nodes");
        Assert.That(map, Is.Not.Null);

        string[] entries = map!.Split(',');
        Assert.That(entries, Has.Length.EqualTo(3), "one entry per node, or advice for the rest is ignored");

        string pool = ValueAfter(plan.Args, "--endpoint")!;
        foreach (string entry in entries)
        {
            string[] halves = entry.Split('=', 2);
            Assert.That(halves, Has.Length.EqualTo(2), $"'{entry}' is not an identity=address pair");
            Assert.That(halves[0], Does.Match(@"^\d+\.\d+\.\d+\.\d+:\d+$"),
                $"'{halves[0]}' is not a Raft endpoint, so no advice will ever match it");
            Assert.That(pool.Split(',').Contains(halves[1]), Is.True,
                $"'{halves[1]}' is not a member of the endpoint pool, so the client will never dial it");
        }

        Assert.That(plan.Notes.Any(n => n.Contains("client routing")), Is.True);
    }

    [Test]
    public void DrivesOneGatewayWhenTheScenarioNamesOne()
    {
        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
              nodes: 3
            workload:
              rows: 5000
              gateway: camus2
            """);

        Assert.That(ValueAfter(plan.Args, "--endpoint"), Is.EqualTo("https://camus2:5096"));
        Assert.That(plan.Notes.Any(n => n.Contains("camus2") && n.Contains("not comparable")), Is.True,
            "a single-gateway number must not be read against a pooled one, so the run says so itself");
    }

    [Test]
    public void RefusesAGatewayThatIsNotANodeOfThisCluster()
    {
        ScenarioException error = Assert.Throws<ScenarioException>(() => Plan("""
            name: s
            cluster:
              name: c
              nodes: 3
            workload:
              rows: 5000
              gateway: camus7
            """))!;

        // Caught at read time: the alternative is a container that starts and fails every request
        // against a DNS name that does not resolve, reported as the cluster being unreachable.
        Assert.That(error.Message, Does.Contain("camus7"));
        Assert.That(error.Message, Does.Contain("camus1, camus2, camus3"));
    }

    [Test]
    public void SeedingAlwaysUsesThePoolEvenWithAGateway()
    {
        ScenarioSpec scenario = ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
              nodes: 3
            workload:
              rows: 5000
              gateway: camus2
            """);
        ClusterPlan plan = ClusterPlan.FromSpec(scenario.Cluster);

        // Setup is not measured, and pushing a dataset through one node would slow every
        // gateway-arm run without producing evidence — and make the arms differ in a second way.
        Assert.That(WorkloadRunner.MeasuredEndpoint(plan, scenario), Is.EqualTo("https://camus2:5096"));
        Assert.That(plan.InternalWorkloadEndpointPool, Does.Contain("camus1").And.Contain("camus3"));
    }

    [Test]
    public void NamesEveryNodeInTheMetricsEndpointPool()
    {
        // The name is the only thing that attributes a sample to a node: a scrape carries its
        // identity in target_info, not in the samples.
        WorkloadRunPlan plan = Plan(Minimal);

        Assert.That(ValueAfter(plan.Args, "--metrics-endpoint"), Is.EqualTo(
            "camus1=http://camus1:5095/metrics,camus2=http://camus2:5095/metrics,camus3=http://camus3:5095/metrics"));
    }

    [Test]
    public void NamesEveryNodeInTheNodeEndpointPool()
    {
        WorkloadRunPlan plan = Plan(Minimal);

        Assert.That(ValueAfter(plan.Args, "--node-endpoint"), Is.EqualTo(
            "camus1=http://camus1:5095,camus2=http://camus2:5095,camus3=http://camus3:5095"));
    }

    [Test]
    public void PassesTheConfiguredScrapeInterval()
    {
        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
            workload:
              metrics_interval: 2s
            """);

        Assert.That(ValueAfter(plan.Args, "--metrics-interval"), Is.EqualTo("2s"));
    }

    [Test]
    public void SkipsMetricsCollectionAndSaysSoWhenTheClusterHasDiagnosticsOff()
    {
        // Asking for a series from nodes that serve no /metrics would produce nothing but failed
        // scrapes, which reads like a dead fleet.
        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
              diagnostics: false
            """);

        Assert.That(plan.Args, Does.Not.Contain("--metrics-endpoint"));
        Assert.That(string.Join(" ", plan.Notes), Does.Contain("diagnostics: false"));
    }

    [Test]
    public void StillCapturesClusterFactsWithDiagnosticsOff()
    {
        // /v1/version, /v1/cluster/health and SHOW VARIABLES are served regardless of diagnostics.
        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
              diagnostics: false
            """);

        Assert.That(plan.Args, Does.Contain("--node-endpoint"));
    }

    [Test]
    public void HonoursAnExplicitOptOut()
    {
        WorkloadRunPlan plan = Plan("""
            name: s
            cluster:
              name: c
            workload:
              node_metrics: false
              cluster_facts: false
            """);

        Assert.That(plan.Args, Does.Not.Contain("--metrics-endpoint"));
        Assert.That(plan.Args, Does.Not.Contain("--node-endpoint"));
        Assert.That(plan.Notes, Is.Empty);
    }

    [Test]
    public void KeepsTheExistingRunFlagsUnchanged()
    {
        // The evidence flags are additive; a scenario that predates them must drive the same run.
        WorkloadRunPlan plan = Plan(Minimal);

        Assert.That(ValueAfter(plan.Args, "--endpoint"), Is.EqualTo("https://camus1:5096,https://camus2:5096,https://camus3:5096"));
        Assert.That(ValueAfter(plan.Args, "--rows"), Is.EqualTo("5000"));
        Assert.That(ValueAfter(plan.Args, "--output"), Is.EqualTo("/tmp/caraxes-output/run"));
        Assert.That(plan.Args[0], Is.EqualTo("run"));
    }

    [Test]
    public void RejectsAMisspelledEvidenceKey()
    {
        // A silently ignored key would leave the run collecting nothing while the scenario claims it.
        Assert.Throws<ScenarioException>(() => ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
            workload:
              node_metric: false
            """));
    }

    [Test]
    public void AcceptsTheNewChecks()
    {
        ScenarioSpec spec = ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
            checks:
              require_client_headroom: true
              require_cluster_facts: true
            """);

        Assert.That(spec.Checks.RequireClientHeadroom, Is.True);
        Assert.That(spec.Checks.RequireClusterFacts, Is.True);
    }

    [Test]
    public void DefaultsToWaitingForLeadershipBeforeMeasuring()
    {
        // A node reports ready before leadership resolves, and seeding creates the ranges that then
        // have to be placed. Measuring across that charges the run for an election it did not cause.
        ScenarioSpec spec = ScenarioSpecReader.Read(Minimal);

        Assert.That(spec.SettleSeconds, Is.EqualTo(30));
    }

    [Test]
    public void AllowsTheSettleWaitToBeTurnedOff()
    {
        ScenarioSpec spec = ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
            settle_seconds: 0
            """);

        Assert.That(spec.SettleSeconds, Is.Zero);
    }

    [Test]
    public void RejectsANegativeSettleWait()
    {
        Assert.Throws<ScenarioException>(() => ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
            settle_seconds: -1
            """));
    }

    [Test]
    public void DefaultsBothNewChecksOff()
    {
        // A reliability scenario asks whether the cluster stayed correct, and a busy generator does
        // not invalidate that answer. These are for a capacity scenario to turn on.
        ScenarioSpec spec = ScenarioSpecReader.Read(Minimal);

        Assert.That(spec.Checks.RequireClientHeadroom, Is.False);
        Assert.That(spec.Checks.RequireClusterFacts, Is.False);
    }
}

/// <summary>
/// Covers how a settled leader map is read. Leadership concentrated on one node is the
/// hot-partition condition, and it is invisible in a throughput number — the run reads as a
/// three-node result while one node's disk and Raft group did all the durable work.
/// </summary>
[TestFixture]
public sealed class LeaderPlacementReadingTests
{
    private static LeaderSnapshot Snapshot(int camus1, int camus2, int camus3)
    {
        Dictionary<string, int> leaders = new() { ["camus1"] = camus1, ["camus2"] = camus2, ["camus3"] = camus3 };
        int resolved = camus1 + camus2 + camus3;
        return new LeaderSnapshot(DateTime.UtcNow, leaders, resolved, resolved);
    }

    private static readonly List<string> Nodes = ["camus1", "camus2", "camus3"];

    [Test]
    public void ReportsNoImbalanceWhenLeadershipIsEven()
    {
        Assert.That(Snapshot(1, 1, 1).Imbalance(Nodes), Is.Zero);
    }

    [Test]
    public void ReportsTheFullSpreadWhenOneNodeLeadsEverything()
    {
        // The shape a real three-node cluster produced on its first settle: every partition on one
        // node. Whatever throughput follows is that node's, not the fleet's.
        LeaderSnapshot snapshot = Snapshot(0, 3, 0);

        Assert.That(snapshot.Imbalance(Nodes), Is.EqualTo(3));
        Assert.That(snapshot.LeadersOn("camus2"), Is.EqualTo(snapshot.ResolvedPartitions));
    }

    [Test]
    public void ExcludesADownNodeFromTheImbalance()
    {
        // A killed node reports no placement at all, so counting it as a permanent zero would make
        // every fault run look permanently imbalanced.
        LeaderSnapshot snapshot = Snapshot(2, 2, 0);

        Assert.That(snapshot.Imbalance(["camus1", "camus2"]), Is.Zero);
    }

    [Test]
    public void FormatsThePlacementForTheVerdictNote()
    {
        Assert.That(Snapshot(0, 3, 0).Format(Nodes), Is.EqualTo("camus1=0  camus2=3  camus3=0  (resolved 3/3)"));
    }
}

/// <summary>
/// Covers the concurrency-sweep axis. It is separate from the parallelism axis on purpose: one sets
/// how much work the client offers at once, the other how far a single query fans out inside the
/// engine, and only the first answers whether a baseline is concurrency-starved.
/// </summary>
[TestFixture]
public sealed class ConcurrencySweepAxisTests
{
    private const string Sweep = """
        name: sweep
        cluster:
          name: sw
          nodes: 3
        workload:
          rows: 2000
          workers: 32
        axes:
          workers: [8, 32, 128]
        """;

    [Test]
    public void ProducesOneCellPerWorkerCount()
    {
        IReadOnlyList<Caraxes.Core.Matrix.MatrixCell> cells =
            Caraxes.Core.Matrix.MatrixExpander.Expand(Caraxes.Core.Matrix.MatrixReader.Read(Sweep));

        Assert.That(cells.Select(c => c.Scenario.Workload.Workers), Is.EqualTo(new[] { 8, 32, 128 }));
    }

    [Test]
    public void VariesTheClientWorkersNotTheQueryParallelism()
    {
        IReadOnlyList<Caraxes.Core.Matrix.MatrixCell> cells =
            Caraxes.Core.Matrix.MatrixExpander.Expand(Caraxes.Core.Matrix.MatrixReader.Read(Sweep));

        Assert.That(cells.Select(c => c.Scenario.Cluster.MaxQueryParallelism).Distinct().Count(), Is.EqualTo(1),
            "the workers axis must not disturb query parallelism");
    }

    [Test]
    public void GivesEachCellItsOwnName()
    {
        // Cells share a run root, so two cells with one name would overwrite each other's artifacts.
        IReadOnlyList<Caraxes.Core.Matrix.MatrixCell> cells =
            Caraxes.Core.Matrix.MatrixExpander.Expand(Caraxes.Core.Matrix.MatrixReader.Read(Sweep));

        Assert.That(cells.Select(c => c.Scenario.Name).Distinct().Count(), Is.EqualTo(cells.Count));
    }

    [Test]
    public void RejectsANonPositiveWorkerCount()
    {
        Assert.Throws<ScenarioException>(() => Caraxes.Core.Matrix.MatrixExpander.Expand(
            Caraxes.Core.Matrix.MatrixReader.Read("""
                name: sweep
                cluster:
                  name: sw
                axes:
                  workers: [0]
                """)));
    }

    [Test]
    public void RejectsAMisspelledAxis()
    {
        Assert.Throws<ScenarioException>(() => Caraxes.Core.Matrix.MatrixReader.Read("""
            name: sweep
            cluster:
              name: sw
            axes:
              worker: [8]
            """));
    }
}

/// <summary>
/// Covers what a matrix cell inherits from its base. The expander used to copy the workload and
/// checks with hand-written field lists, and those lists had fallen behind the specs: a matrix that
/// asked for <c>kind: bank</c> silently ran <c>accounts</c>, reporting a conflict-free workload's
/// throughput under a contended workload's name. These tests exist so a field added later cannot
/// reintroduce that.
/// </summary>
[TestFixture]
public sealed class MatrixCellInheritanceTests
{
    private static Caraxes.Core.Matrix.MatrixCell FirstCell(string yml) =>
        Caraxes.Core.Matrix.MatrixExpander.Expand(Caraxes.Core.Matrix.MatrixReader.Read(yml))[0];

    [Test]
    public void CarriesTheWorkloadKind()
    {
        // The defect: the cell ran the default 'accounts' while the file said 'bank'.
        Caraxes.Core.Matrix.MatrixCell cell = FirstCell("""
            name: m
            cluster:
              name: c
            workload:
              kind: bank
              rows: 2000
            axes:
              workers: [8]
            """);

        Assert.That(cell.Scenario.Workload.Kind, Is.EqualTo("bank"));
    }

    [Test]
    public void CarriesEveryWorkloadFieldTheBaseSet()
    {
        Caraxes.Core.Matrix.MatrixCell cell = FirstCell("""
            name: m
            cluster:
              name: c
            workload:
              kind: fanout
              tables: 4
              rows: 4000
              reconcile_timeout: 900
              metrics_interval: 2s
              node_metrics: false
              cluster_facts: false
            """);

        Assert.That(cell.Scenario.Workload.Kind, Is.EqualTo("fanout"));
        Assert.That(cell.Scenario.Workload.Tables, Is.EqualTo(4));
        Assert.That(cell.Scenario.Workload.ReconcileTimeout, Is.EqualTo(900));
        Assert.That(cell.Scenario.Workload.MetricsInterval, Is.EqualTo("2s"));
        Assert.That(cell.Scenario.Workload.NodeMetrics, Is.False);
        Assert.That(cell.Scenario.Workload.ClusterFacts, Is.False);
    }

    [Test]
    public void CarriesEveryCheckTheBaseSet()
    {
        Caraxes.Core.Matrix.MatrixCell cell = FirstCell("""
            name: m
            cluster:
              name: c
            checks:
              require_node_health: false
              require_client_headroom: true
              require_cluster_facts: true
            """);

        Assert.That(cell.Scenario.Checks.RequireNodeHealth, Is.False);
        Assert.That(cell.Scenario.Checks.RequireClientHeadroom, Is.True);
        Assert.That(cell.Scenario.Checks.RequireClusterFacts, Is.True);
    }

    [Test]
    public void CarriesTheSettleWait()
    {
        Caraxes.Core.Matrix.MatrixCell cell = FirstCell("""
            name: m
            cluster:
              name: c
            settle_seconds: 60
            """);

        Assert.That(cell.Scenario.SettleSeconds, Is.EqualTo(60));
    }

    [Test]
    public void GivesEachCellAnIndependentWorkload()
    {
        // Cells must not share mutable state: the axis sets Workers on one, and the others must keep
        // the base value.
        IReadOnlyList<Caraxes.Core.Matrix.MatrixCell> cells = Caraxes.Core.Matrix.MatrixExpander.Expand(
            Caraxes.Core.Matrix.MatrixReader.Read("""
                name: m
                cluster:
                  name: c
                workload:
                  kind: bank
                  rows: 2000
                axes:
                  workers: [8, 64]
                """));

        Assert.That(cells[0].Scenario.Workload.Workers, Is.EqualTo(8));
        Assert.That(cells[1].Scenario.Workload.Workers, Is.EqualTo(64));
        Assert.That(cells.All(c => c.Scenario.Workload.Kind == "bank"), Is.True);
        Assert.That(cells[0].Scenario.Workload, Is.Not.SameAs(cells[1].Scenario.Workload));
    }
}

/// <summary>
/// Covers the ambient host-load reading. It exists because a six-run A/B was measured against an
/// unrelated process taking 2.3 cores, and every other signal looked healthy: the load generator
/// reported 4% CPU and no warnings, because the generator was fine — the machine underneath was not.
/// </summary>
[TestFixture]
public sealed class HostLoadTests
{
    [Test]
    public void ReadsALoadAverageOnThisPlatform()
    {
        HostLoadSample? sample = HostLoad.Read();

        // macOS and Linux both provide getloadavg; a null here on either would mean the P/Invoke
        // broke, which is exactly the regression worth catching.
        Assert.That(sample, Is.Not.Null);
        Assert.That(sample!.ProcessorCount, Is.GreaterThan(0));
        Assert.That(sample.One, Is.GreaterThanOrEqualTo(0));
    }

    [Test]
    public void NormalisesLoadAgainstTheCoreCount()
    {
        // 30.9 on 10 cores was the reading that invalidated a measurement; 2.6 on 10 was the quiet
        // machine it was re-run on.
        Assert.That(new HostLoadSample(30.9, 21.2, 12.9, 10).PerCore, Is.EqualTo(3.09).Within(0.01));
        Assert.That(new HostLoadSample(2.65, 3.66, 15.62, 10).PerCore, Is.EqualTo(0.265).Within(0.01));
    }

    [Test]
    public void CallsAnOversubscribedHostContended()
        => Assert.That(HostLoad.IsContended(new HostLoadSample(30.9, 21.2, 12.9, 10)), Is.True);

    [Test]
    public void LeavesAQuietHostAlone()
        => Assert.That(HostLoad.IsContended(new HostLoadSample(2.65, 3.66, 15.62, 10)), Is.False);

    [Test]
    public void JudgesOnTheOneMinuteAverageNotTheFifteen()
    {
        // The 15-minute figure still carries the earlier contention long after the machine is free,
        // so judging on it would refuse a run on a box that is now quiet.
        Assert.That(HostLoad.IsContended(new HostLoadSample(2.0, 3.0, 25.0, 10)), Is.False);
    }

    [Test]
    public void DefaultsTheQuietHostCheckOff()
    {
        // A reliability scenario still answers its question on a loaded machine; only a capacity
        // claim depends on the box being idle.
        ScenarioSpec spec = ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
            """);

        Assert.That(spec.Checks.RequireQuietHost, Is.False);
    }

    [Test]
    public void AcceptsTheQuietHostCheck()
    {
        ScenarioSpec spec = ScenarioSpecReader.Read("""
            name: s
            cluster:
              name: c
            checks:
              require_quiet_host: true
            """);

        Assert.That(spec.Checks.RequireQuietHost, Is.True);
    }

    [Test]
    public void GradesTheAmbientSampleAndSaysWhatItSaw()
    {
        Assert.That(HostLoad.GradeAmbient(new HostLoadSample(3.13, 3.0, 3.0, 16)), Is.Null);

        string? failure = HostLoad.GradeAmbient(new HostLoadSample(9.2, 9.0, 9.0, 16));
        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain("before the run"),
            "the message must name which sample failed, or the next reader re-derives it from the code");
    }

    [Test]
    public void FailsTheQuietHostCheckWhenAmbientLoadCouldNotBeMeasured()
        => Assert.That(HostLoad.GradeAmbient(null), Is.Not.Null,
            "a run that asked for a quiet machine and cannot be told whether it got one has not met its condition");

    [Test]
    public void TheRunSOwnLoadCannotFailIt()
    {
        // The regression this pins: accounts-2k-w128 (2026-09-01) began at ambient 3.13 on 16 cores
        // and was failed at 10.15 sampled after the workload — its own three nodes plus the
        // generator — with exact reconciliation, zero failures, and the highest throughput yet
        // measured on that host. Grading the later reading fails a capacity run for succeeding at
        // loading the machine, and does so more readily the higher the concurrency.
        HostLoadSample ambient = new(3.13, 3.0, 3.0, 16);
        HostLoadSample afterTheRun = new(10.15, 9.0, 6.0, 16);

        Assert.That(HostLoad.GradeAmbient(ambient), Is.Null, "the machine was quiet when the run began");
        Assert.That(HostLoad.IsContended(afterTheRun), Is.True,
            "the later reading is genuinely 'busy' — which is exactly why it must not be the graded one");
    }
}

/// <summary>
/// A host that sleeps mid-run produces an artifact that looks entirely normal: the cluster resumes,
/// the window completes, and the verdict reads PASS. These tests pin the one signal that can tell —
/// a monotonic clock that stops while the wall clock does not — because the failure mode is a run
/// that gets quoted as a measurement of an interval the machine never experienced.
/// </summary>
[TestFixture]
public sealed class SuspendDetectorTests
{
    [Test]
    public void AnAwakeHostIsNotFlagged()
    {
        SuspendDetector detector = SuspendDetector.Start();

        Assert.That(detector.HostSlept, Is.False);
        Assert.That(SuspendDetector.Describe(detector.Suspended, detector.Wall), Is.Null);
    }

    [Test]
    public void SchedulingNoiseIsNotASuspend()
        => Assert.That(SuspendDetector.Describe(TimeSpan.FromMilliseconds(400), TimeSpan.FromMinutes(12)), Is.Null,
            "NTP slew and scheduling jitter are milliseconds; a suspend is seconds to hours");

    [Test]
    public void ASleptHostFailsAndSaysHowLongAndWhyItMatters()
    {
        // The real case: a 12-table seed appeared to stall for 6h18m — three node logs silent in the
        // same second, resuming together — and the run would have reported PASS. The laptop had slept.
        string? failure = SuspendDetector.Describe(TimeSpan.FromMinutes(378), TimeSpan.FromMinutes(384));

        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain("6h18m"), "name the duration; it is what identifies the cause");
        Assert.That(failure, Does.Contain("repeat it"),
            "there is no salvage — say so, or someone will try to interpret the numbers");
    }

    [Test]
    public void ABackwardsWallClockStepReadsAsNoSuspendRatherThanNegativeSleep()
    {
        SuspendDetector detector = SuspendDetector.Start();

        Assert.That(detector.Suspended, Is.GreaterThanOrEqualTo(TimeSpan.Zero));
        Assert.That(SuspendDetector.Describe(TimeSpan.FromSeconds(-30), TimeSpan.FromMinutes(5)), Is.Null);
    }
}
