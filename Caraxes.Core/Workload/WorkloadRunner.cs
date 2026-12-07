/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Cluster;

namespace Caraxes.Core.Workload;

/// <summary>Exit code of one workload invocation, with the workload's exit-code contract decoded.</summary>
public sealed record WorkloadInvocation(int ExitCode)
{
    /// <summary>0 = summary valid AND reconciliation passed.</summary>
    public bool Ok => ExitCode == 0;

    /// <summary>1 = the run was invalid, reconciliation failed, or the tool threw.</summary>
    public bool InvalidRun => ExitCode == 1;

    /// <summary>2 = usage/precondition error (bad flags, output dir exists, dataset missing).</summary>
    public bool UsageError => ExitCode == 2;
}

/// <summary>The measured run's command line plus anything the operator should hear about how it was
/// composed — notably a capture that was asked for and had to be skipped.</summary>
public sealed record WorkloadRunPlan(IReadOnlyList<string> Args, IReadOnlyList<string> Notes);

/// <summary>
/// Drives <c>CamusDB.Workload</c> against a running cluster from inside the cluster's Docker
/// network. The workload runs in a one-shot container based on the node image — which already
/// trusts the baked dev CA — with a framework-dependent publish of the workload bind-mounted in,
/// so it reaches nodes over TLS by their <c>camusN</c> DNS names with no host-side trust changes.
/// Artifacts land in a bind-mounted directory on the host.
/// </summary>
public sealed class WorkloadRunner
{
    private readonly ClusterPlan plan;

    private readonly string publishDir;

    /// <summary>Artifacts mount point inside the workload container.</summary>
    private const string ContainerArtifactsDir = "/artifacts";

    /// <summary>Published workload mount point inside the workload container.</summary>
    private const string ContainerWorkloadDir = "/workload";

    /// <summary>
    /// Where the measured run writes its artifacts: the container's own filesystem, not the artifacts
    /// mount. The harness copies the directory out with <c>docker cp</c> after the workload exits.
    ///
    /// <para>On Docker Desktop for macOS, a file that a container is still writing through a bind
    /// mount can lose pages: each <c>docker run</c> of another container while the workload wrote
    /// <c>history.edn</c> (the leader-transfer fault starts one per transfer) left a page-aligned run
    /// of NUL bytes in the host copy, ending at the moment that container started. Elle then cannot
    /// parse the history, so the run has no verdict. A file that never crosses the mount while it is
    /// written cannot lose pages that way. Under <c>/tmp</c> because the Linux <c>--user</c> mapping
    /// can write nowhere else in the image.</para>
    /// </summary>
    internal const string ContainerRunOutputRoot = "/tmp/caraxes-output";

    public WorkloadRunner(ClusterPlan plan, string publishDir)
    {
        this.plan = plan;
        this.publishDir = publishDir;
    }

    /// <summary>
    /// Publishes the workload (framework-dependent, so the same output runs under the node image's
    /// runtime). Returns the publish directory.
    ///
    /// <para>This publishes on every run rather than reusing whatever is already in the directory. It
    /// used to skip when the DLL existed, which silently pinned every scenario to the binary built by
    /// the first run that ever used that directory: correctness checks added to the workload afterwards
    /// never executed, and their absence from the verdict was indistinguishable from them passing. A
    /// repeat publish is incremental and costs a few seconds; running an unknown, older correctness
    /// check costs the meaning of every run in between.</para>
    ///
    /// <para>The publish sets <c>RollForward=Major</c>. CamusDB.Workload targets net10.0, and a node
    /// image built for .NET 11 carries only the .NET 11 runtime, where a net10.0 app without roll-forward
    /// refuses to start. With Major it runs on .NET 10 when the image has it and on the next major
    /// runtime only when it does not.</para>
    /// </summary>
    public async Task EnsurePublishedAsync(CancellationToken cancellationToken = default)
    {
        string project = Path.Combine(plan.Spec.EffectiveCamusdbRepo, "CamusDB.Workload", "CamusDB.Workload.csproj");
        if (!File.Exists(project))
            throw new InvalidOperationException(
                $"workload project not found at {project}; is 'camusdb_repo' ({plan.Spec.EffectiveCamusdbRepo}) a CamusDB checkout?");

        Directory.CreateDirectory(publishDir);
        Console.WriteLine($"==> publishing CamusDB.Workload to {publishDir}");
        await ProcessRunner.RunCheckedAsync(
            "dotnet",
            ["publish", project, "-c", "Release", "-p:RollForward=Major", "-o", publishDir, "--nologo", "-v", "quiet"],
            streamOutput: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Seeds the dataset (creates the database if absent). Setup is never measured.</summary>
    public async Task<WorkloadInvocation> InitAsync(
        Caraxes.Core.Scenario.ScenarioSpec scenario, string hostArtifactsDir, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> workloadArgs = BuildInitArgs(plan, scenario);

        Console.WriteLine(
            $"==> seeding {scenario.Workload.Rows} rows over {scenario.Workload.Tables} table(s) " +
            $"into '{scenario.Workload.Database}'" +
            (scenario.Workload.Kind == "tpch"
                ? $", then loading TPC-H at scale {(scenario.Workload.TpchScale > 0 ? TpchScaleText(scenario.Workload.TpchScale) : "0.01")}"
                : scenario.Workload.Kind == "tpcc"
                    ? $", then loading TPC-C for {Math.Max(1, scenario.Workload.TpccWarehouses)} warehouse(s) at scale " +
                      (scenario.Workload.TpccScale > 0 ? TpchScaleText(scenario.Workload.TpccScale) : "1")
                    : ""));
        return await RunContainerAsync(workloadArgs, hostArtifactsDir, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>init</c> command line. Only the <c>tpch</c> and <c>tpcc</c> kinds are named to it: every other
    /// shape seeds the same dataset and sets its own table up during <c>run</c>, so their command line is
    /// unchanged.
    /// </summary>
    public static IReadOnlyList<string> BuildInitArgs(ClusterPlan plan, Caraxes.Core.Scenario.ScenarioSpec scenario)
    {
        List<string> workloadArgs =
        [
            "init",
            "--endpoint", plan.InternalWorkloadEndpointPool,
            "--database", scenario.Workload.Database,
            "--seed", scenario.Workload.Seed.ToString(),
            "--rows", scenario.Workload.Rows.ToString(),
            "--payload-bytes", scenario.Workload.PayloadBytes.ToString(),
            "--batch", scenario.Workload.Batch.ToString(),
        ];
        AppendCommonFlags(workloadArgs, scenario.Workload);

        if (scenario.Workload.Kind == "tpch")
        {
            workloadArgs.Add("--workload");
            workloadArgs.Add("tpch");
            AppendTpchScale(workloadArgs, scenario.Workload);
            AppendIfPositive(workloadArgs, "--tpch-load-connections", scenario.Workload.TpchLoadConnections);
        }
        if (scenario.Workload.Kind == "tpcc")
        {
            workloadArgs.Add("--workload");
            workloadArgs.Add("tpcc");
            AppendTpccSize(workloadArgs, scenario.Workload);
            AppendIfPositive(workloadArgs, "--tpcc-load-connections", scenario.Workload.TpccLoadConnections);
        }
        return workloadArgs;
    }

    /// <summary>The size goes to both verbs: <c>run</c> refuses a database loaded at another one.</summary>
    private static void AppendTpccSize(List<string> args, Caraxes.Core.Scenario.WorkloadSpec workload)
    {
        AppendIfPositive(args, "--tpcc-warehouses", workload.TpccWarehouses);
        if (workload.TpccScale > 0)
        {
            args.Add("--tpcc-scale");
            args.Add(TpchScaleText(workload.TpccScale));
        }
    }

    private static string TpchScaleText(double scale)
        => scale.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The scale goes to both verbs: <c>run</c> refuses a database loaded at another one.</summary>
    private static void AppendTpchScale(List<string> args, Caraxes.Core.Scenario.WorkloadSpec workload)
    {
        if (workload.TpchScale > 0)
        {
            args.Add("--tpch-scale");
            args.Add(TpchScaleText(workload.TpchScale));
        }
    }

    /// <summary>
    /// Runs the measured workload, writing artifacts to <c>{containerOutputSubdir}</c> under the
    /// mounted artifacts directory. That subdirectory must not already exist (the workload
    /// refuses a pre-existing output dir), so the caller passes a fresh name.
    /// </summary>
    public async Task<WorkloadInvocation> RunAsync(
        Caraxes.Core.Scenario.ScenarioSpec scenario,
        string hostArtifactsDir,
        string containerOutputSubdir,
        CancellationToken cancellationToken = default)
    {
        // The workload refuses a pre-existing --output directory (so a real run never clobbers
        // another's artifacts). On a re-run of the same scenario the harness intends replacement, so
        // clear the prior output first — the run directory is disposable, gitignored output.
        string hostOutput = Path.Combine(hostArtifactsDir, containerOutputSubdir);
        if (Directory.Exists(hostOutput))
            Directory.Delete(hostOutput, recursive: true);

        WorkloadRunPlan runPlan = BuildRunArgs(plan, scenario, containerOutputSubdir);

        Console.WriteLine(
            $"==> running workload ({scenario.Workload.Mode}-loop, {scenario.Workload.Duration}, " +
            $"{scenario.EffectiveLocking}/{scenario.EffectiveIsolation})");
        foreach (string note in runPlan.Notes)
            Console.WriteLine($"    {note}");

        foreach ((string key, string value) in scenario.Workload.Env)
            Console.WriteLine($"    workload container environment: {key}={value}");

        return await RunContainerAsync(runPlan.Args, hostArtifactsDir, cancellationToken, containerOutputSubdir, scenario.Workload.Env)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Where the measured run sends its requests: the endpoint pool by default, or one node when the
    /// scenario names a gateway.
    ///
    /// <para>Only the measured run honours it. Seeding always uses the pool, because setup is not
    /// measured and pushing a whole dataset through a single node would slow every gateway-arm run
    /// for no evidence — and would make the two arms differ in a second way.</para>
    /// </summary>
    public static string MeasuredEndpoint(ClusterPlan plan, Caraxes.Core.Scenario.ScenarioSpec scenario)
        => string.IsNullOrWhiteSpace(scenario.Workload.Gateway)
            ? plan.InternalWorkloadEndpointPool
            : plan.InternalWorkloadEndpoint(scenario.Workload.Gateway);

    /// <summary>
    /// Builds the measured run's command line. Separated from the invocation so the argument
    /// construction — which decides what evidence a run collects — is testable without docker.
    /// </summary>
    public static WorkloadRunPlan BuildRunArgs(
        ClusterPlan plan, Caraxes.Core.Scenario.ScenarioSpec scenario, string containerOutputSubdir)
    {
        List<string> workloadArgs =
        [
            "run",
            "--endpoint", MeasuredEndpoint(plan, scenario),
            "--database", scenario.Workload.Database,
            "--output", $"{ContainerRunOutputRoot}/{containerOutputSubdir}",
            "--seed", scenario.Workload.Seed.ToString(),
            "--rows", scenario.Workload.Rows.ToString(),
            "--payload-bytes", scenario.Workload.PayloadBytes.ToString(),
            "--mode", scenario.Workload.Mode,
            "--target-ops", scenario.Workload.TargetOps.ToString(),
            "--workers", scenario.Workload.Workers.ToString(),
            "--read-percent", scenario.Workload.ReadPercent.ToString(),
            "--write-percent", scenario.Workload.WritePercent.ToString(),
            "--writes-per-transaction", scenario.Workload.WritesPerTransaction.ToString(),
            "--duration", scenario.Workload.Duration,
            "--warmup", scenario.Workload.Warmup,
            "--drain", scenario.Workload.Drain,
            "--connections", scenario.Workload.Connections.ToString(),
            "--max-in-flight", scenario.Workload.MaxInFlight.ToString(),
            "--locking", scenario.EffectiveLocking,
            "--isolation", scenario.EffectiveIsolation,
            "--workload", scenario.Workload.Kind,
        ];
        if (scenario.Workload.ExpectFaults)
            workloadArgs.Add("--expect-faults");

        // 0 means "leave the workload's own default" rather than passing an explicit 0, which the
        // workload would clamp to a 1-second budget and reintroduce the false-unavailable verdict.
        if (scenario.Workload.ReconcileTimeout > 0)
        {
            workloadArgs.Add("--reconcile-timeout");
            workloadArgs.Add(scenario.Workload.ReconcileTimeout.ToString());
        }

        // Passed only when the scenario sets it: the workload's own default is off, and an image built
        // before the probe existed rejects an unknown flag, so unset must mean "say nothing".
        if (!string.IsNullOrWhiteSpace(scenario.Workload.ScanProbeInterval))
        {
            workloadArgs.Add("--scan-probe-interval");
            workloadArgs.Add(scenario.Workload.ScanProbeInterval.Trim());
            if (scenario.Workload.ScanProbeTimeout > 0)
            {
                workloadArgs.Add("--scan-probe-timeout");
                workloadArgs.Add(scenario.Workload.ScanProbeTimeout.ToString());
            }
        }

        // Passed only when set, so 0 keeps the workload's own defaults, the same rule as the timeouts.
        if (scenario.Workload.Kind == "append")
        {
            AppendIfPositive(workloadArgs, "--append-keys", scenario.Workload.AppendKeys);
            AppendIfPositive(workloadArgs, "--append-max-writes-per-key", scenario.Workload.AppendMaxWritesPerKey);
            AppendIfPositive(workloadArgs, "--append-max-txn-length", scenario.Workload.AppendMaxTxnLength);
        }

        if (scenario.Workload.Kind == "rw")
        {
            AppendIfPositive(workloadArgs, "--rw-keys", scenario.Workload.RwKeys);
            AppendIfPositive(workloadArgs, "--rw-max-writes-per-key", scenario.Workload.RwMaxWritesPerKey);
            AppendIfPositive(workloadArgs, "--rw-max-txn-length", scenario.Workload.RwMaxTxnLength);
            AppendIfSet(workloadArgs, "--rw-key-type", scenario.Workload.RwKeyType);
            AppendIfSet(workloadArgs, "--rw-access", scenario.Workload.RwAccess);
        }

        if (scenario.Workload.Kind == "predicate")
        {
            AppendIfPositive(workloadArgs, "--predicate-groups", scenario.Workload.PredicateGroups);
            AppendIfPositive(workloadArgs, "--predicate-group-size", scenario.Workload.PredicateGroupSize);
            AppendIfPositive(workloadArgs, "--predicate-max-writes-per-group", scenario.Workload.PredicateMaxWritesPerGroup);
            AppendIfPositive(workloadArgs, "--predicate-max-txn-length", scenario.Workload.PredicateMaxTxnLength);
            AppendIfSet(workloadArgs, "--predicate-read", scenario.Workload.PredicateRead);
        }

        // The Elle shapes' wire mode and key distribution, passed only when set so an older workload
        // build that lacks the flags still runs the explicit, default-distribution arm.
        if (scenario.Workload.IsElleKind)
        {
            AppendIfSet(workloadArgs, "--txn-mode", scenario.Workload.TxnMode);
            AppendIfSet(workloadArgs, "--elle-key-distribution", scenario.Workload.ElleKeyDistribution);
        }

        AppendIfPositive(workloadArgs, "--stop-after-completed", scenario.Workload.StopAfterCompleted);

        if (scenario.Workload.Kind == "tokens")
            AppendIfPositive(workloadArgs, "--tokens", scenario.Workload.Tokens);

        if (scenario.Workload.Kind == "tpch")
        {
            AppendTpchScale(workloadArgs, scenario.Workload);
            AppendIfSet(workloadArgs, "--tpch-queries", scenario.Workload.TpchQueries.Replace(" ", ""));
        }

        if (scenario.Workload.Kind == "tpcc")
            AppendTpccSize(workloadArgs, scenario.Workload);

        List<string> notes = [];

        if (scenario.Workload.IsElleKind && scenario.Workload.TxnMode is "autocommit" or "pipeline")
            notes.Add(scenario.Workload.TxnMode == "autocommit"
                ? "Elle transactions run as autocommit statements (no BEGIN; one statement per transaction); a separate server path from the explicit arm"
                : "Elle transactions sent as pipelined frames (BEGIN in the first frame, commit in the last); a separate server path from the explicit arm");

        if (scenario.Workload.StopAfterCompleted > 0)
            notes.Add(
                $"the measured window ends after {scenario.Workload.StopAfterCompleted:N0} completed operations or " +
                $"{scenario.Workload.Duration}, whichever comes first; rates are over the time actually measured");

        // Said out loud because it changes what the number means: a single-gateway run is not
        // comparable to a pooled one, and the endpoint string is otherwise buried in a command line
        // nobody reads back.
        if (!string.IsNullOrWhiteSpace(scenario.Workload.Gateway))
            notes.Add(
                $"ALL requests routed through the single gateway '{scenario.Workload.Gateway}' " +
                "(not the endpoint pool); not comparable to a pooled run");

        // Per-node metric collection needs something to scrape. Asking for it on a cluster with
        // diagnostics off would produce a series of nothing but failed scrapes, which reads like a
        // dead fleet — so it is skipped, and the skip is said out loud rather than inferred later
        // from an artifact that is missing.
        if (scenario.Workload.NodeMetrics && plan.Spec.Diagnostics)
        {
            workloadArgs.Add("--metrics-endpoint");
            workloadArgs.Add(plan.InternalMetricsEndpoints);
            workloadArgs.Add("--metrics-interval");
            workloadArgs.Add(scenario.Workload.MetricsInterval);
            notes.Add($"collecting per-node metrics every {scenario.Workload.MetricsInterval} from {plan.Nodes.Count} node(s)");
        }
        else if (scenario.Workload.NodeMetrics)
        {
            notes.Add("per-node metrics NOT collected: the cluster spec has 'diagnostics: false', so no node serves /metrics");
        }

        // Cluster facts do not need diagnostics: /v1/version, /v1/cluster/health and SHOW VARIABLES
        // are always served. A node image built before /v1/version existed simply records that probe
        // as failed and still contributes the rest.
        if (scenario.Workload.ClusterFacts)
        {
            workloadArgs.Add("--node-endpoint");
            workloadArgs.Add(plan.InternalNodeEndpoints);
        }

        // Learned client routing, measured run only — seeding stays on the pool for the same reason the
        // gateway option does: setup is not measured, and routing it would make the arms differ twice.
        if (!string.IsNullOrWhiteSpace(scenario.Workload.RoutingMode))
        {
            workloadArgs.Add("--routing-mode");
            workloadArgs.Add(scenario.Workload.RoutingMode);
            workloadArgs.Add("--routing-nodes");
            workloadArgs.Add(plan.RoutingTrustMap);
            notes.Add(
                $"client routing '{scenario.Workload.RoutingMode}' over {plan.Nodes.Count} mapped node(s)");
        }

        // Client connection options, measured run only, for the same reason as routing: the seed is not
        // measured, and a client knob under test must differ between arms exactly once.
        if (!string.IsNullOrWhiteSpace(scenario.Workload.ConnectionOptions))
        {
            workloadArgs.Add("--connection-options");
            workloadArgs.Add(scenario.Workload.ConnectionOptions);
            notes.Add($"client connection options '{scenario.Workload.ConnectionOptions}'");
        }

        // Pipelined write transactions, measured run only and passed only when set: the workload's own
        // default is sequential, an older image rejects an unknown flag, and the manifest marks the run as
        // a different client, so the arm must say so in its notes as the routing and option arms do.
        if (scenario.Workload.Pipeline)
        {
            workloadArgs.Add("--pipeline");
            notes.Add("write transactions sent as pipelined frames (two exchanges per bank transfer); not comparable to sequential runs");
        }

        // The driver's round-trip profile, measured run only and passed only when set: an older
        // workload rejects an unknown flag. It adds a few measurements to every operation on the
        // generator, so the arm says so.
        if (scenario.Workload.ClientRoundTripProfile)
        {
            workloadArgs.Add("--client-round-trip-profile");
            notes.Add("driver round-trip profile collected (client-round-trip.csv); the generator records extra measurements per operation");
        }

        AppendCommonFlags(workloadArgs, scenario.Workload);
        return new WorkloadRunPlan(workloadArgs, notes);
    }

    private static void AppendIfPositive(List<string> args, string flag, long value)
    {
        if (value <= 0)
            return;
        args.Add(flag);
        args.Add(value.ToString());
    }

    private static void AppendIfSet(List<string> args, string flag, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        args.Add(flag);
        args.Add(value.Trim());
    }

    /// <summary>
    /// Flags that must be identical on <c>init</c> and <c>run</c>. The table count belongs here: it
    /// shapes the schema the seeder writes, and a <c>run</c> that disagrees with the <c>init</c> looks
    /// for tables that were never created.
    /// </summary>
    private static void AppendCommonFlags(List<string> args, Caraxes.Core.Scenario.WorkloadSpec workload)
    {
        args.Add("--tables");
        args.Add(workload.Tables.ToString());
        if (workload.NoAutoPrepare)
            args.Add("--no-auto-prepare");
        if (workload.RequestTimeout > 0)
        {
            args.Add("--request-timeout");
            args.Add(workload.RequestTimeout.ToString());
        }
    }

    /// <summary>
    /// The <c>--user</c> (and matching <c>HOME</c>) arguments the workload container needs so its
    /// artifacts are owned by whoever invoked the harness, or an empty list where the platform
    /// already does that.
    ///
    /// <para>Under rootful Docker on Linux the container runs as root, so everything it writes into
    /// the bind-mounted artifacts directory lands <c>root:root</c> — the run directory included.
    /// The harness then cannot write <c>node-log-{node}.txt</c> beside those artifacts and every
    /// capture fails with "Access to the path … is denied", which is how a whole gate campaign can
    /// finish with no node logs at all. Running the container as the invoking user fixes the
    /// ownership at the source, so both the container and the harness can write the directory.</para>
    ///
    /// <para>Docker Desktop on macOS already maps container UIDs onto the host user, so files come
    /// out host-owned there and this must stay empty: pinning a macOS UID the image has no passwd
    /// entry for would break runs that currently work. <c>HOME</c> is redirected because the
    /// mapped UID likewise has no home directory inside the image, and a runtime that decides to
    /// write under <c>$HOME</c> must not fail on a directory it cannot create.</para>
    /// </summary>
    public static IReadOnlyList<string> BuildUserArgs() =>
        OperatingSystem.IsLinux()
            ? ["--user", $"{Libc.getuid()}:{Libc.getgid()}", "-e", "HOME=/tmp"]
            : [];

    /// <summary>
    /// The workload container's name, derived from the cluster so it says which run abandoned it.
    ///
    /// <para><c>--rm</c> only fires on a clean exit, so a harness killed mid-workload leaves the
    /// container running — and because it is not part of the compose project, it survives
    /// <c>compose down</c> holding an endpoint on the cluster network, which then cannot be removed
    /// and blocks every later run on the fixed subnet. Anonymous, it could only be found by
    /// inspecting network endpoints; named, it is one <c>docker rm -f</c> away and carries the
    /// Caraxes prefix that marks it as this harness's own wreckage.</para>
    /// </summary>
    public static string ContainerName(ClusterPlan plan) => $"{plan.ProjectName}-workload";

    /// <summary>
    /// Runs the workload container. With <paramref name="copyOutSubdir"/> set, the workload writes that
    /// subdirectory under <see cref="ContainerRunOutputRoot"/>, and it is copied to the same name under
    /// <paramref name="hostArtifactsDir"/> after the workload exits. The container is then kept until
    /// the copy is done, so it runs without <c>--rm</c> and is removed here.
    /// </summary>
    private async Task<WorkloadInvocation> RunContainerAsync(
        IReadOnlyList<string> workloadArgs,
        string hostArtifactsDir,
        CancellationToken cancellationToken,
        string? copyOutSubdir = null,
        IReadOnlyDictionary<string, string>? env = null)
    {
        Directory.CreateDirectory(hostArtifactsDir);

        string containerName = ContainerName(plan);

        // A fixed name collides with a container an earlier interrupted run left behind, and docker
        // refuses the whole `run` on the collision. That container is dead work by construction —
        // runs of one cluster are sequential — so clear it rather than failing the new run.
        await ProcessRunner.RunAsync(
            "docker", ["rm", "--force", containerName], cancellationToken: cancellationToken).ConfigureAwait(false);

        List<string> dockerArgs = copyOutSubdir is null
            ? ["run", "--rm"]
            : ["run"];
        dockerArgs.AddRange(
        [
            "--name", containerName,
            "--network", plan.NetworkName,
        ]);
        dockerArgs.AddRange(BuildUserArgs());
        if (env is not null)
        {
            foreach ((string key, string value) in env)
            {
                dockerArgs.Add("-e");
                dockerArgs.Add($"{key}={value}");
            }
        }

        dockerArgs.AddRange(
        [
            "-v", $"{Path.GetFullPath(publishDir)}:{ContainerWorkloadDir}:ro",
            "-v", $"{Path.GetFullPath(hostArtifactsDir)}:{ContainerArtifactsDir}",
            "--entrypoint", "dotnet",
            plan.Spec.EffectiveImage,
            $"{ContainerWorkloadDir}/CamusDB.Workload.dll",
        ]);
        dockerArgs.AddRange(workloadArgs);

        // The workload's own non-zero exit (invalid run / usage) is data the caller branches on,
        // not a harness failure, so this uses RunAsync (never throws on exit code) and streams the
        // workload's console output through for live progress.
        if (copyOutSubdir is null)
        {
            ProcessResult result = await ProcessRunner.RunAsync(
                "docker", dockerArgs, streamOutput: true, cancellationToken: cancellationToken).ConfigureAwait(false);

            return new WorkloadInvocation(result.ExitCode);
        }

        try
        {
            ProcessResult result = await ProcessRunner.RunAsync(
                "docker", dockerArgs, streamOutput: true, cancellationToken: cancellationToken).ConfigureAwait(false);

            await CopyOutAsync(containerName, copyOutSubdir, hostArtifactsDir, cancellationToken).ConfigureAwait(false);
            return new WorkloadInvocation(result.ExitCode);
        }
        finally
        {
            // Not the caller's token: a cancelled run must still not leave the container behind.
            await ProcessRunner.RunAsync("docker", ["rm", "--force", containerName]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Copies the run's output directory out of the stopped workload container. A workload that failed
    /// before it created the directory leaves nothing to copy; that is said, and the missing artifacts
    /// are then reported by the verdict like any other run that wrote none.
    /// </summary>
    private static async Task CopyOutAsync(
        string containerName, string subdir, string hostArtifactsDir, CancellationToken cancellationToken)
    {
        string hostOutput = Path.Combine(hostArtifactsDir, subdir);

        // `docker cp` into an existing directory nests the source inside it (run/run), so the target
        // must not exist. RunAsync already cleared a prior run's output; this covers anything since.
        if (Directory.Exists(hostOutput))
            Directory.Delete(hostOutput, recursive: true);

        ProcessResult copy = await ProcessRunner.RunAsync(
            "docker",
            ["cp", $"{containerName}:{ContainerRunOutputRoot}/{subdir}", Path.GetFullPath(hostOutput)],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (copy.ExitCode != 0)
            Console.WriteLine($"==> could not copy the workload output out of the container: {copy.StdErr.Trim()}");
    }
}

/// <summary>Real user and group of the harness process, for mapping the workload container onto
/// them. .NET exposes no managed <c>getuid</c>, and these are the whole of what is needed.</summary>
internal static class Libc
{
    // DllImport rather than the source-generated LibraryImport: the latter requires
    // AllowUnsafeBlocks across the whole project, which is a large change to buy two syscalls
    // that marshal nothing.
    [System.Runtime.InteropServices.DllImport("libc")]
    internal static extern uint getuid();

    [System.Runtime.InteropServices.DllImport("libc")]
    internal static extern uint getgid();
}
