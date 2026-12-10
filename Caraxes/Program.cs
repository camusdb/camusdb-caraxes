/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using CommandLine;
using Caraxes.Cli;
using Caraxes.Core.Cluster;
using Caraxes.Core.LeaderBalance;
using Caraxes.Core.Matrix;
using Caraxes.Core.Scenario;

using CancellationTokenSource shutdown = new();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

try
{
    return await Parser.Default.ParseArguments<UpOptions, DownOptions, StatusOptions, LogsOptions, RunOptions, MatrixOptions, LeaderBalanceOptions, CheckDdlOptions>(args)
        .MapResult(
            (UpOptions o) => RunClusterAsync(o, orch => orch.UpAsync(o.SkipBuild, TimeSpan.FromSeconds(o.ReadyTimeoutSeconds), shutdown.Token)),
            (DownOptions o) => RunClusterAsync(o, orch => orch.DownAsync(o.KeepVolumes, shutdown.Token)),
            (StatusOptions o) => RunClusterAsync(o, orch => orch.PrintStatusAsync(shutdown.Token)),
            (LogsOptions o) => RunClusterAsync(o, orch => orch.LogsAsync(o.Node, o.Tail, shutdown.Token)),
            (RunOptions o) => RunScenarioAsync(o, shutdown.Token),
            (MatrixOptions o) => RunMatrixAsync(o, shutdown.Token),
            (LeaderBalanceOptions o) => RunLeaderBalanceAsync(o, shutdown.Token),
            (CheckDdlOptions o) => Task.FromResult(CheckDdl(o)),
            _ => Task.FromResult(2)).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Interrupted.");
    return 130;
}

static async Task<int> RunClusterAsync(CommonOptions options, Func<ClusterOrchestrator, Task> action)
{
    try
    {
        ClusterSpec spec = ClusterSpecReader.ReadFile(options.Spec);
        ClusterOrchestrator orchestrator = new(spec, options.RunRoot);
        await action(orchestrator).ConfigureAwait(false);
        return 0;
    }
    catch (ClusterSpecException e)
    {
        Console.Error.WriteLine($"Spec error: {e.Message}");
        return 2;
    }
    catch (OperationCanceledException)
    {
        throw;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"Caraxes failed: {e.GetType().Name}: {e.Message}");
        return 1;
    }
}

static async Task<int> RunScenarioAsync(RunOptions options, CancellationToken cancellationToken)
{
    try
    {
        ScenarioSpec scenario = ScenarioSpecReader.ReadFile(options.Scenario);
        if (options.CorrectnessOnly)
            scenario.Checks.GradeRecovery = false;

        ScenarioRunner runner = new(scenario, options.RunRoot, options.Tag);
        ScenarioVerdict verdict = await runner.RunAsync(options.SkipBuild, cancellationToken).ConfigureAwait(false);
        // A failed scenario is a non-zero exit so a matrix driver or CI can branch on it.
        return verdict.Passed ? 0 : 1;
    }
    catch (ScenarioException e)
    {
        Console.Error.WriteLine($"Scenario error: {e.Message}");
        return 2;
    }
    catch (OperationCanceledException)
    {
        throw;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"Caraxes failed: {e.GetType().Name}: {e.Message}");
        return 1;
    }
}

static int CheckDdl(CheckDdlOptions options)
{
    try
    {
        ScenarioSpec scenario = ScenarioSpecReader.ReadFile(options.Scenario);
        if (scenario.Ddl is null)
        {
            Console.Error.WriteLine($"Scenario error: {options.Scenario} has no ddl block");
            return 2;
        }

        string history = Path.Combine(options.Run, "ddl-history.jsonl");
        string logs = Path.Combine(options.Run, "artifacts", "run");
        int resolverLines = Directory.Exists(logs)
            ? Directory.GetFiles(logs, "node-log-*.txt").Sum(f => File.ReadLines(f).Count(l => l.Contains("Resolved change set") && l.Contains("left pending")))
            : 0;

        Caraxes.Core.Ddl.DdlCheckResult result = Caraxes.Core.Ddl.DdlChecker.Check(Caraxes.Core.Ddl.DdlHistory.Read(history), scenario.Ddl, resolverLines);
        bool passed = result.Passed(scenario.Ddl);
        Console.WriteLine($"ddl check: {(passed ? "PASS" : "FAIL")} — {history}");
        foreach ((string template, Caraxes.Core.Ddl.DdlTemplateStats stats) in result.Templates)
            Console.WriteLine($"  {template}: {stats.Committed}/{stats.Migrations} committed, {stats.Aborted} aborted, {stats.Unknown} unknown" +
                              (stats.Codes.Count > 0 ? $" ({string.Join(", ", stats.Codes.Select(c => $"{c.Key} {c.Value}"))})" : ""));
        Console.WriteLine($"  observations {result.Observations} ({result.FencedObservations} fenced, {result.InWindowObservations} in a COMMIT window), " +
                          $"final {result.FinalObservations}, branch {result.BranchObservations}, base moved {result.BaseMoved}, unknown commits {result.UnknownCommits}, " +
                          $"kills {result.Kills}/{result.KillAttempts}{(result.KillMisses > 0 ? $" ({result.KillMisses} after their holder ended)" : "")} (next commit after a kill: median {result.KillToCommitMedianSeconds} s, max {result.KillToCommitMaxSeconds} s), resolver lines {result.ResolverLines}, longest stall {result.LongestStallSeconds} s, " +
                          $"longest lock wait {result.LongestLockWaitSeconds} s ({result.OvertakenLockWaits} overtaken)");
        foreach (IGrouping<string, Caraxes.Core.Ddl.DdlFinding> group in result.Violations.GroupBy(v => v.Class))
        {
            Console.WriteLine($"  VIOLATION {group.Key}: {result.ViolationCounts[group.Key]}");
            foreach (Caraxes.Core.Ddl.DdlFinding v in options.All ? group : group.Take(5))
                Console.WriteLine($"    {v.Message}");
        }

        foreach (IGrouping<string, Caraxes.Core.Ddl.DdlFinding> group in result.Findings.GroupBy(f => f.Class))
        {
            Console.WriteLine($"  finding {group.Key}{(scenario.Ddl.FailsOn(group.Key) ? " (graded)" : "")}: {result.FindingCounts[group.Key]}");
            foreach (Caraxes.Core.Ddl.DdlFinding f in options.All ? group : group.Take(5))
                Console.WriteLine($"    {f.Message}");
        }

        foreach (string vacuous in result.Vacuous)
            Console.WriteLine($"  VACUOUS: {vacuous}");
        return passed ? 0 : 1;
    }
    catch (ScenarioException e)
    {
        Console.Error.WriteLine($"Scenario error: {e.Message}");
        return 2;
    }
    catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Caraxes failed: {e.GetType().Name}: {e.Message}");
        return 1;
    }
}

static async Task<int> RunLeaderBalanceAsync(LeaderBalanceOptions options, CancellationToken cancellationToken)
{
    try
    {
        ClusterSpec spec = ClusterSpecReader.ReadFile(options.Spec);
        LeaderBalanceTest test = new(spec, options.RunRoot);
        LeaderBalanceVerdict verdict = await test.RunAsync(options.SkipBuild, cancellationToken).ConfigureAwait(false);
        return verdict.Passed ? 0 : 1;
    }
    catch (ClusterSpecException e)
    {
        Console.Error.WriteLine($"Spec error: {e.Message}");
        return 2;
    }
    catch (OperationCanceledException)
    {
        throw;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"Caraxes failed: {e.GetType().Name}: {e.Message}");
        return 1;
    }
}

static async Task<int> RunMatrixAsync(MatrixOptions options, CancellationToken cancellationToken)
{
    try
    {
        MatrixSpec matrix = MatrixReader.ReadFile(options.Matrix);
        if (options.ListCells)
        {
            foreach (string cell in MatrixRunner.ListCells(matrix))
                Console.WriteLine(cell);
            return 0;
        }

        if (options.CorrectnessOnly)
            matrix.Checks.GradeRecovery = false;

        MatrixRunner runner = new(matrix, options.RunRoot);
        List<string> onlyCells = options.Cells.Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
        IReadOnlyList<MatrixCellResult> results = await runner.RunAsync(cancellationToken, onlyCells).ConfigureAwait(false);
        // Non-zero when any cell failed, so CI can gate on a whole sweep.
        return results.All(r => r.Verdict.Passed) ? 0 : 1;
    }
    catch (ScenarioException e)
    {
        Console.Error.WriteLine($"Matrix error: {e.Message}");
        return 2;
    }
    catch (OperationCanceledException)
    {
        throw;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"Caraxes failed: {e.GetType().Name}: {e.Message}");
        return 1;
    }
}
