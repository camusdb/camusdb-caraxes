/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using Caraxes.Core.Cluster;
using Caraxes.Core.Editions;
using Caraxes.Core.Nemesis;
using Caraxes.Core.Scenario;
using Caraxes.Core.Schema;

namespace Caraxes.Tests;

/// <summary>The <c>editions:</c> block in a scenario file, the <c>edition-phase</c> fault, and the rules that judge the
/// answers and the rows, none of which need a cluster.</summary>
[TestFixture]
public sealed class EditionsTests
{
    private static readonly IReadOnlySet<string> AllChanges = EditionsSpec.ChangeNames.ToHashSet();

    private static readonly EditionPlan Plan = EditionPlan.Build(1, "base", EditionShape.Initial, AllChanges);

    private static EditionSpan Active(double from) => new()
    {
        Kind = EditionPhaseKind.Active, Edition = "base", Shape = Plan.From, NewEdition = "e1", NewShape = Plan.To, From = from,
    };

    private static EditionSpan Stable(string edition, EditionShape shape, double from) => new()
    {
        Kind = EditionPhaseKind.Stable, Edition = edition, Shape = shape, From = from,
    };

    private static JsonElement[] Row(params object[] values) => values.Select(v => JsonSerializer.SerializeToElement(v)).ToArray();

    private static List<string> Collect(Action<EditionLedger> act, int rows = 3)
    {
        List<string> classes = [];
        act(new EditionLedger(rows, (cls, _) => classes.Add(cls)));
        return classes;
    }

    [Test]
    public void AMigrationWithEveryChangeAddsItsColumnBeforeItsOtherStatementsAndRenamesTheTableLast()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Plan.Statements.Select(s => s.Kind),
                Is.EqualTo(new[] { "add", "type", "drop", "rename-column", "rename-index", "create-table", "drop-table", "rename-table" }));
            Assert.That(Plan.To, Is.EqualTo(new EditionShape("ed_t1", true, "note1", "x1", 1, "ed_ix_w1", "ed_side1")));
        });
    }

    [Test]
    public void ATypeChangeAlwaysRenamesTheTable()
    {
        for (int seed = 0; seed < 50; seed++)
        {
            EditionPlan plan = EditionPlan.Draw(1, "base", EditionShape.Initial, new Dictionary<string, int> { ["type"] = 100 }, new Random(seed));
            Assert.That(plan.To.Table, Is.EqualTo("ed_t1"));
        }
    }

    [Test]
    public void ARowOfTheOtherEditionIsAMismatch()
    {
        string[] oldColumns = ["id", "w", "amt", "note0", "x0", "cnt", "bal"];
        string[] newColumns = ["id", "w", "amt", "note1", "x1", "cnt", "bal"];
        Assert.Multiple(() =>
        {
            Assert.That(Plan.From.Mismatch(oldColumns, Row(1, 1001, 250.25, "n1001", 1, 0, 100), true), Is.Null);
            Assert.That(Plan.To.Mismatch(newColumns, Row(1, 1001, 1001, "n1001", 2, 0, 100), true), Is.Null);
            Assert.That(Plan.To.Mismatch(newColumns, Row(1, 1001, 250.25, "n1001", 2, 0, 100), true), Does.StartWith("amt = "));
            Assert.That(Plan.To.Mismatch(newColumns, Row(1, 1001, 1001, "n1000", 2, 0, 100), true), Does.StartWith("note1 = "));
            Assert.That(Plan.To.Mismatch(newColumns, Row(1, 1001, 1001, "n1001", 1, 0, 100), true), Does.StartWith("x1 = "));
            Assert.That(Plan.To.Mismatch(oldColumns, Row(1, 1001, 250.25, "n1001", 1, 0, 100), true), Does.StartWith("columns "));
        });
    }

    [Test]
    public void ARequestIsJudgedByEveryStateThatItsTimeOverlaps()
    {
        EditionTimeline timeline = new();
        EditionSpan before = timeline.Open(Stable("base", Plan.From, 0));
        EditionRequest toNew = new("e1", "ed_t1", ["x1"]), old = new("base", "ed_t0", []), none = new(null, "ed_t0", []);

        Assert.That(timeline.Explains(EditionTimeline.NotSelectable, toNew, 10, 20), Is.True, "no such edition before the COMMIT was sent");

        EditionSpan active = timeline.Open(Active(100));
        timeline.CloseOthers(active, 200);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.ShapesOf(toNew, 50, 99), Is.Empty);
            Assert.That(timeline.ShapesOf(toNew, 120, 130), Has.Count.EqualTo(1), "the COMMIT is in flight");
            Assert.That(timeline.Explains(EditionTimeline.NotSelectable, toNew, 120, 130), Is.True);
            Assert.That(timeline.Explains(EditionTimeline.NotSelectable, toNew, 201, 210), Is.False, "the COMMIT answered");
            Assert.That(timeline.ShapesOf(none, 201, 210), Is.EqualTo(new[] { Plan.From }));
        });

        EditionSpan after = timeline.Open(Stable("e1", Plan.To, 300));
        timeline.CloseOthers(after, 400);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.ShapesOf(old, 390, 395), Has.Count.EqualTo(1), "the completion is in flight");
            Assert.That(timeline.ShapesOf(old, 401, 410), Is.Empty, "the completion answered");
            Assert.That(timeline.Explains(EditionTimeline.NotSelectable, old, 401, 410), Is.True);
            Assert.That(timeline.Explains(EditionTimeline.UnknownTable, none, 401, 410), Is.True);
            Assert.That(before.Open, Is.False);
        });
    }

    [Test]
    public void ADeadlineClosesThePreviousEditionAndTheRequestsWithNoEdition()
    {
        EditionSpan closed = new() { Kind = EditionPhaseKind.Closed, Edition = "base", Shape = Plan.From, NewEdition = "e1", NewShape = Plan.To, From = 0 };
        Assert.Multiple(() =>
        {
            Assert.That(EditionTimeline.Bind(closed, new("base", "ed_t0", [])).Refusal, Is.EqualTo(EditionTimeline.DeadlinePassed));
            Assert.That(EditionTimeline.Bind(closed, new(null, "ed_t0", [])).Refusal, Is.EqualTo(EditionTimeline.DeadlinePassed));
            Assert.That(EditionTimeline.Bind(closed, new("e1", "ed_t1", [])).Shape, Is.EqualTo(Plan.To));
            Assert.That(EditionTimeline.Bind(closed, new("gone", "ed_t1", [])).Refusal, Is.EqualTo(EditionTimeline.NotSelectable));
        });
    }

    [Test]
    public void ARequestWithNoEditionFindsTheNewTableNameAndWritesAsThePreviousEdition()
    {
        EditionTimeline timeline = new();
        timeline.Open(Active(0));
        EditionRequest newName = new(null, "ed_t1", []), oldName = new(null, "ed_t0", []);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.ShapesOf(newName, 1, 2), Is.EqualTo(new[] { Plan.To }));
            Assert.That(timeline.ExplainsValueRefusal(newName, 1, 2), Is.True);
            Assert.That(timeline.ExplainsValueRefusal(oldName, 1, 2), Is.False);
            Assert.That(timeline.ExplainsValueRefusal(new("e1", "ed_t1", []), 1, 2), Is.False);
        });
    }

    [Test]
    public void ATransactionKeepsTheEditionOfItsFirstStatement()
    {
        EditionTimeline timeline = new();
        EditionSpan active = timeline.Open(Active(0));
        EditionSpan after = timeline.Open(Stable("e1", Plan.To, 100));
        timeline.CloseOthers(after, 200);
        EditionRequest none = new(null, "ed_t0", []), toNew = new("e1", "ed_t1", []);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.Explains(EditionTimeline.NotSelectable, none, 50, 120), Is.False);
            Assert.That(timeline.ExplainsBound(EditionTimeline.NotSelectable, none, 50, 60, 120), Is.True);
            Assert.That(timeline.ExplainsBound(EditionTimeline.NotSelectable, none, 50, 60, 70), Is.False, "nothing completed yet");
            Assert.That(timeline.ExplainsBound(EditionTimeline.NotSelectable, toNew, 50, 60, 120), Is.False, "the new edition stays");
            Assert.That(active.Open, Is.False);
        });
    }

    [Test]
    public void ARequestCrossesACommitOnlyWhileBothStatesArePossible()
    {
        EditionTimeline timeline = new();
        timeline.Open(Stable("base", Plan.From, 0));
        timeline.CloseOthers(timeline.Open(Active(100)), 200);
        EditionRequest old = new(null, "ed_t0", []), early = new("e1", "ed_t1", []);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.CrossesCommit(old, 10, 50), Is.False);
            Assert.That(timeline.CrossesCommit(old, 90, 150), Is.True);
            Assert.That(timeline.CrossesCommit(old, 201, 210), Is.False);
            Assert.That(timeline.CrossesCommit(early, 90, 150), Is.False, "the new edition has no meaning before the COMMIT");
        });
    }

    [Test]
    public void AChainOfAcknowledgedWritesIsClean()
    {
        Assert.That(Collect(ledger =>
        {
            EditionWrite first = ledger.Start(1, 1, 10, "a");
            ledger.End(first, EditionWriteOutcome.Committed, 20);
            EditionWrite unknown = ledger.Start(1, first.W, 30, "b");
            ledger.End(unknown, EditionWriteOutcome.Unknown, 40);
            EditionWrite last = ledger.Start(1, unknown.W, 50, "c");
            ledger.End(last, EditionWriteOutcome.Committed, 60);
            ledger.Bump(2, acked: true);
            ledger.Bump(2, acked: false);
            ledger.Read(1, first.W, 25, 35, "r");
            ledger.Final(new Dictionary<long, (long, long)> { [1] = (last.W, 0), [2] = (2, 1), [3] = (3, 0) }, "end");
        }), Is.Empty);
    }

    [Test]
    public void TheLedgerNamesEachKindOfLoss()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Collect(l =>
            {
                EditionWrite a = l.Start(1, 1, 10, "a"), b = l.Start(1, 1, 10, "b");
                l.End(a, EditionWriteOutcome.Committed, 20);
                l.End(b, EditionWriteOutcome.Committed, 21);
            }), Is.EqualTo(new[] { "lost-update" }));

            Assert.That(Collect(l =>
            {
                l.End(l.Start(1, 1, 10, "a"), EditionWriteOutcome.Committed, 20);
                l.Read(1, 1, 30, 31, "r");
            }), Is.EqualTo(new[] { "stale-read" }));

            Assert.That(Collect(l =>
            {
                EditionWrite a = l.Start(1, 1, 10, "a");
                l.End(a, EditionWriteOutcome.Refused, 20);
                l.Read(1, a.W, 30, 31, "r");
            }), Is.EqualTo(new[] { "dirty-read" }));

            Assert.That(Collect(l => l.Read(1, 77, 30, 31, "r")), Is.EqualTo(new[] { "garbage" }));
            Assert.That(Collect(l => l.ReadAll([(1, 1), (2, 2), (2, 2)], 30, 31, "r")), Is.EqualTo(new[] { "duplicate-row", "missing-row" }));

            Assert.That(Collect(l =>
            {
                l.End(l.Start(1, 1, 10, "a"), EditionWriteOutcome.Committed, 20);
                l.Bump(2, acked: true);
                l.Final(new Dictionary<long, (long, long)> { [1] = (1, 0), [2] = (2, 0), [3] = (3, 0) }, "end");
            }), Is.EqualTo(new[] { "lost-write", "lost-increment" }));
        });
    }

    [Test]
    public void ARowMayBeAbsentOnlyAroundItsInsertAndItsDelete()
    {
        EditionLedger ledger = new(3, (cls, text) => Assert.Fail($"{cls}: {text}"));
        long key = ledger.NewKey();
        EditionWrite insert = ledger.Start(key, 0, 10, "i");
        Assert.That(ledger.CountBounds(11, 12), Is.EqualTo((3L, 4L)));
        ledger.End(insert, EditionWriteOutcome.Committed, 20);
        Assert.Multiple(() =>
        {
            Assert.That(ledger.MayBeAbsent(key, 15, 25), Is.True);
            Assert.That(ledger.MayBeAbsent(key, 21, 25), Is.False);
            Assert.That(ledger.MayBeAbsent(1, 0, 1), Is.False);
            Assert.That(ledger.CountBounds(21, 25), Is.EqualTo((4L, 4L)));
        });

        EditionWrite refused = ledger.Start(key, insert.W, 30, "d", delete: true);
        Assert.That(ledger.MayBeAbsent(key, 31, 35), Is.True);
        ledger.End(refused, EditionWriteOutcome.Refused, 40);
        Assert.That(ledger.MayBeAbsent(key, 41, 45), Is.False);

        ledger.End(ledger.Start(key, insert.W, 50, "d", delete: true), EditionWriteOutcome.Committed, 60);
        Assert.That(ledger.CountBounds(61, 65), Is.EqualTo((3L, 3L)));
        ledger.Final(new Dictionary<long, (long, long)> { [1] = (1, 0), [2] = (2, 0), [3] = (3, 0) }, "end");
    }

    [Test]
    public async Task AFaultAndAMigrationMeetInThePhaseTheFaultNames()
    {
        EditionPhaseGate gate = new();
        NodePlan node = ClusterPlan.FromSpec(new ClusterSpec { Name = "t" }).Nodes[0];
        Assert.That(gate.Meet("commit", "lane1", node, "COMMIT"), Is.Null, "no fault waits");

        Task<EditionMeeting?> waiting = gate.WaitAsync("commit", TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.That(gate.Meet("fill", "lane1", node, "ALTER"), Is.Null);
        EditionMeeting? met = gate.Meet("commit", "lane1", node, "COMMIT");
        Assert.That(await waiting, Is.SameAs(met));
        Assert.That(gate.Meet("commit", "lane1", node, "COMMIT"), Is.Null, "one fault hits one migration");
        Assert.That(await gate.WaitAsync("commit", TimeSpan.FromMilliseconds(10), CancellationToken.None), Is.Null);

        (met!.InjectInv, met.InjectOk, met.StatementInv, met.StatementEnd) = (100, 200, 150, 180);
        Assert.That(met.Hit, Is.True, "the kill cut the statement off before docker answered");
        (met.StatementInv, met.StatementEnd) = (10, 90);
        Assert.That(met.Hit, Is.False);
    }

    [Test]
    public void AnEditionBlockGoesToTheSchemaRoute()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SqlRest.RouteFor("BEGIN EDITION 'v2'"), Is.EqualTo("/execute-sql-ddl"));
            Assert.That(SqlRest.RouteFor("BEGIN"), Is.EqualTo("/execute-sql-query"));
            Assert.That(SqlRest.RouteFor("SHOW EDITIONS"), Is.EqualTo("/execute-sql-query"));
        });
    }

    private static string Scenario(string editions, string camusdb, string nemesis = "") => $"""
        name: t
        cluster:
          name: t
          nodes: 3
          partitions: 3
          replication_factor: 3
          camusdb: {camusdb}
        workload:
          kind: bank
          database: caraxes
          duration: 60s
        editions:
        {editions}
        {nemesis}
        """;

    private const string Settings = "{ transactional_ddl_enabled: true, edition_min_deadline_ms: 1000, edition_recent_use_ms: 3000 }";

    [Test]
    public void ABlockAndItsPhaseFaultAreRead()
    {
        ScenarioSpec spec = ScenarioSpecReader.Read(Scenario("  lanes: 3\n  endings: { complete: 1 }\n  require: { phase_hits: 2 }", Settings,
            "nemesis:\n  events:\n    - { at: 5s, fault: edition-phase, phase: commit, action: partition, victim: other, kill_wait_seconds: 30 }"));
        IFault fault = FaultFactory.Create(spec.Nemesis!.Events[0], new NemesisContext(null!));
        Assert.Multiple(() =>
        {
            Assert.That(spec.Editions!.Lanes, Is.EqualTo(3));
            Assert.That(spec.Editions.Endings, Is.EqualTo(new Dictionary<string, int> { ["complete"] = 1 }), "a given map replaces the default one");
            Assert.That(spec.Editions.Require.PhaseHits, Is.EqualTo(2));
            Assert.That(fault, Is.InstanceOf<EditionPhaseFault>());
            Assert.That(fault.Kind, Is.EqualTo("edition-phase"));
        });
    }

    [TestCase("  lanez: 1", Settings, "", "lanez")]
    [TestCase("  endings: { finish: 1 }", Settings, "", "finish")]
    [TestCase("  tolerate: [nothing]", Settings, "", "nothing")]
    [TestCase("  lanes: 1", "{ edition_recent_use_ms: 3000 }", "", "edition_min_deadline_ms")]
    [TestCase("  lanes: 1", "{ edition_min_deadline_ms: 1000 }", "", "edition_recent_use_ms")]
    [TestCase("  lanes: 1", Settings, "nemesis:\n  events:\n    - { at: 5s, fault: edition-phase }", "phase must be one of")]
    [TestCase("  lanes: 1", Settings, "nemesis:\n  events:\n    - { at: 5s, fault: kill, phase: fill }", "only meaningful for the edition-phase fault")]
    public void AWrongBlockNamesItsProblem(string editions, string camusdb, string nemesis, string expected)
    {
        Exception? refused = Assert.Catch(() => ScenarioSpecReader.Read(Scenario(editions, camusdb, nemesis)));
        Assert.That(refused!.Message, Does.Contain(expected));
    }
}
