/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using CommandLine;

namespace Caraxes.Cli;

/// <summary>Options shared by every verb: the cluster spec that defines the target.</summary>
public abstract class CommonOptions
{
    [Option("spec", Required = true, HelpText = "Path to the cluster spec YAML")]
    public string Spec { get; set; } = "";

    [Option("run-root", Required = false,
        HelpText = "Directory holding per-cluster run artifacts (default: ./runs)")]
    public string? RunRoot { get; set; }
}

[Verb("up", HelpText = "Build the image, generate artifacts, start the cluster, and wait until every node is ready")]
public sealed class UpOptions : CommonOptions
{
    [Option("skip-build", Required = false, Default = false,
        HelpText = "Reuse the existing image instead of rebuilding it from the camusdb repo; ignored when the dev certificate has to be regenerated")]
    public bool SkipBuild { get; set; }

    [Option("ready-timeout", Required = false, Default = 180,
        HelpText = "Seconds to wait for all nodes to report ready before failing")]
    public int ReadyTimeoutSeconds { get; set; }
}

[Verb("down", HelpText = "Stop the cluster and remove its containers, network, and volumes")]
public sealed class DownOptions : CommonOptions
{
    [Option("keep-volumes", Required = false, Default = false,
        HelpText = "Keep the data volumes so a later 'up' resumes with the same data")]
    public bool KeepVolumes { get; set; }
}

[Verb("status", HelpText = "Show per-node health and the cluster's partition placement table")]
public sealed class StatusOptions : CommonOptions
{
}

[Verb("logs", HelpText = "Print a node's container logs")]
public sealed class LogsOptions : CommonOptions
{
    [Option("node", Required = true, HelpText = "Node name (camus1..camusN)")]
    public string Node { get; set; } = "";

    [Option("tail", Required = false, Default = 200, HelpText = "Number of trailing log lines")]
    public int Tail { get; set; }
}

[Verb("run", HelpText = "Run a scenario: bring the cluster up, drive the workload, collect artifacts, render a verdict, and tear down")]
public sealed class RunOptions
{
    [Option("scenario", Required = true, HelpText = "Path to the scenario YAML")]
    public string Scenario { get; set; } = "";

    [Option("run-root", Required = false,
        HelpText = "Directory holding run artifacts (default: ./runs)")]
    public string? RunRoot { get; set; }

    [Option("skip-build", Required = false, Default = false,
        HelpText = "Reuse the existing image instead of rebuilding it from the camusdb repo; ignored when the dev certificate has to be regenerated")]
    public bool SkipBuild { get; set; }

    [Option("tag", Required = false,
        HelpText = "Suffix for the run directory, so repeated runs of one scenario keep their artifacts side by side (runs/scenarios/<name>-<tag>). Use it to establish a baseline: a median needs several matched runs, and without a tag each run deletes the one before it.")]
    public string? Tag { get; set; }

    [Option("correctness-only", Required = false, Default = false,
        HelpText = "Do not fail the run on the recovery rules (recovery time and throughput recovery); report them as NOT GRADED. Elle, reconciliation, the divergent-apply check, node health and the total-outage rule still grade the run. For CI runners, whose speed says nothing about the change.")]
    public bool CorrectnessOnly { get; set; }
}

[Verb("check-ddl", HelpText = "Check a run's DDL history again (ddl-history.jsonl) against the scenario's ddl block, without a cluster")]
public sealed class CheckDdlOptions
{
    [Option("scenario", Required = true, HelpText = "Path to the scenario YAML whose ddl block the run used")]
    public string Scenario { get; set; } = "";

    [Option("run", Required = true, HelpText = "The run directory (runs/scenarios/<name>[-<tag>]), which holds ddl-history.jsonl and the node logs")]
    public string Run { get; set; } = "";

    [Option("all", Required = false, Default = false, HelpText = "Print every kept message, not the first five of each class")]
    public bool All { get; set; }
}

[Verb("matrix", HelpText = "Run a cartesian sweep of scenarios and write a cross-cell report")]
public sealed class MatrixOptions
{
    [Option("matrix", Required = true, HelpText = "Path to the matrix YAML")]
    public string Matrix { get; set; } = "";

    [Option("cell", Required = false, Separator = ',',
        HelpText = "Run only these cells of the matrix (names as --list-cells prints them; repeatable or comma-separated). A CI driver uses this to run one cell per job.")]
    public IEnumerable<string> Cells { get; set; } = Array.Empty<string>();

    [Option("list-cells", Required = false, Default = false,
        HelpText = "Print the name of every cell the matrix expands to, one per line, and exit without running anything.")]
    public bool ListCells { get; set; }

    [Option("correctness-only", Required = false, Default = false,
        HelpText = "As for run: report the recovery-time and throughput-recovery rules as NOT GRADED instead of failing a cell on them, for a machine whose speed is not known.")]
    public bool CorrectnessOnly { get; set; }

    [Option("run-root", Required = false,
        HelpText = "Directory holding run artifacts (default: ./runs)")]
    public string? RunRoot { get; set; }
}

[Verb("leader-balance", HelpText = "Test the Raft leader balancer: kill the busiest leader, restart it, and check the balancer moves leadership back")]
public sealed class LeaderBalanceOptions
{
    [Option("spec", Required = true, HelpText = "Path to the cluster spec YAML")]
    public string Spec { get; set; } = "";

    [Option("run-root", Required = false,
        HelpText = "Directory holding run artifacts (default: ./runs)")]
    public string? RunRoot { get; set; }

    [Option("skip-build", Required = false, Default = false,
        HelpText = "Reuse the existing image instead of rebuilding it from the camusdb repo; ignored when the dev certificate has to be regenerated")]
    public bool SkipBuild { get; set; }
}
