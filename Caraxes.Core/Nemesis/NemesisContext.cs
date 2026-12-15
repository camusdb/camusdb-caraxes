/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Backup;
using Caraxes.Core.Cluster;

namespace Caraxes.Core.Nemesis;

/// <summary>A node the <c>add-node</c> fault brought into the cluster during the run, with what seeded it.</summary>
public sealed record JoinedNode(
    NodePlan Node,
    string SeededFrom,
    string? SeedLeafBackupId,
    RestoreOutcome? SeedRestore,
    IReadOnlyList<string> Seeds,
    double JoinSeconds,
    int HostedPartitions);

/// <summary>
/// What a fault may need beyond the node it targets: the shared probes, the orchestrator (to write a
/// joiner's config, copy a restore, name the backup mount), the restore bound, and the registry of
/// nodes added during the run, which the verification reads after the workload. Process and network
/// faults ignore all of it.
/// </summary>
public sealed class NemesisContext
{
    public NemesisContext(
        HttpProbes probes, ClusterOrchestrator? orchestrator = null, TimeSpan? restoreTimeout = null, string database = "caraxes")
    {
        Probes = probes;
        Orchestrator = orchestrator;
        RestoreTimeout = restoreTimeout ?? TimeSpan.FromHours(1);
        Database = database;
    }

    public HttpProbes Probes { get; }

    /// <summary>The workload's database, which the <c>sql</c> fault's statements run in.</summary>
    public string Database { get; }

    private readonly Lock sqlGate = new();

    private readonly List<SqlStatementOutcome> sqlStatements = [];

    /// <summary>Every <c>sql</c> event's outcome, in completion order. Read by the verdict and the
    /// schema verification after the workload.</summary>
    public IReadOnlyList<SqlStatementOutcome> SqlStatements
    {
        get
        {
            lock (sqlGate)
                return sqlStatements.ToList();
        }
    }

    public void RecordSql(SqlStatementOutcome outcome)
    {
        lock (sqlGate)
            sqlStatements.Add(outcome);
    }

    private readonly List<MigrationOutcome> migrations = [];

    /// <summary>Every <c>migrate</c> event's outcome, in completion order. Read by the verification after the
    /// workload.</summary>
    public IReadOnlyList<MigrationOutcome> Migrations
    {
        get
        {
            lock (sqlGate)
                return migrations.ToList();
        }
    }

    public void RecordMigration(MigrationOutcome outcome)
    {
        lock (sqlGate)
            migrations.Add(outcome);
    }

    private readonly List<SplitOutcome> splitOutcomes = [];

    /// <summary>Every <c>split</c> event's outcome, in completion order. Read by the verdict after the
    /// workload: a scheduled cutover that did not commit fails the run.</summary>
    public IReadOnlyList<SplitOutcome> SplitOutcomes
    {
        get
        {
            lock (sqlGate)
                return splitOutcomes.ToList();
        }
    }

    public void RecordSplit(SplitOutcome outcome)
    {
        lock (sqlGate)
            splitOutcomes.Add(outcome);
    }

    private readonly List<Caraxes.Core.Ddl.DdlKillRecord> ddlKills = [];

    /// <summary>Every <c>kill-ddl-txn</c> event's outcome. Also written to <see cref="DdlHistory"/> when the scenario runs
    /// a <c>ddl:</c> block, on its clock (<see cref="DdlNow"/>).</summary>
    public IReadOnlyList<Caraxes.Core.Ddl.DdlKillRecord> DdlKills
    {
        get
        {
            lock (sqlGate)
                return ddlKills.ToList();
        }
    }

    public void RecordDdlKill(Caraxes.Core.Ddl.DdlKillRecord record)
    {
        lock (sqlGate)
            ddlKills.Add(record);
        DdlHistory?.Add(record);
    }

    /// <summary>The history of the scenario's DDL driver, when it has one.</summary>
    public Caraxes.Core.Ddl.DdlHistory? DdlHistory { get; set; }

    /// <summary>The DDL driver's clock, in milliseconds; a fault that writes to <see cref="DdlHistory"/> stamps with it.</summary>
    public Func<double>? DdlNow { get; set; }

    /// <summary>A DDL migration that has staged a constraint on a shared table and not sent COMMIT yet (its node, id and
    /// staging statement), or null; the <c>pause-ddl-stager</c> fault freezes its node.</summary>
    public Func<(string Node, long Id, string Sql)?>? DdlStager { get; set; }

    /// <summary>Where an <c>edition-phase</c> fault waits for a migration of the <c>editions:</c> block, or null without one.</summary>
    public Caraxes.Core.Editions.EditionPhaseGate? EditionGate { get; set; }

    public ClusterOrchestrator? Orchestrator { get; }

    /// <summary>Bound on the restore that seeds a joiner; the node aborts a restore whose request is cut off.</summary>
    public TimeSpan RestoreTimeout { get; }

    /// <summary>Nodes added during the run, in join order. Appended by the fault once the node is a
    /// Voter, read by the verification.</summary>
    public List<JoinedNode> JoinedNodes { get; } = [];

    /// <summary>Every node container the <c>add-node</c> fault started, joined or not, so its log is
    /// captured with the fleet's: the log of a joiner that never became a Voter is the evidence.</summary>
    public List<NodePlan> LaunchedNodes { get; } = [];
}
