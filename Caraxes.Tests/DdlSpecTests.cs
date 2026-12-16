/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using Caraxes.Core.Ddl;
using Caraxes.Core.Nemesis;
using Caraxes.Core.Scenario;
using Caraxes.Core.Schema;

namespace Caraxes.Tests;

/// <summary>The <c>ddl:</c> block in a scenario file, the <c>kill-ddl-txn</c> fault, and the pieces of the driver that do
/// not need a cluster.</summary>
[TestFixture]
public sealed class DdlSpecTests
{
    private static ScenarioSpec Read(string ddl, string camusdb = "", string kind = "bank", string nemesis = "") => ScenarioSpecReader.Read($"""
        name: s
        cluster:
          name: c
        {camusdb}
        workload:
          kind: {kind}
          duration: 60s
          warmup: 10s
        ddl:
        {ddl}
        {nemesis}
        """);

    [Test]
    public void ADdlBlockGetsItsDefaults()
    {
        ScenarioSpec scenario = Read("  migrators: 3");
        DdlSpec ddl = scenario.Ddl!;

        Assert.That(ddl.Migrators, Is.EqualTo(3));
        Assert.That(ddl.Uses("chain_view"), Is.True);
        Assert.That(ddl.Uses("chain_view_unlocked"), Is.False);
        Assert.That(ddl.EffectiveStartAfter("10s"), Is.EqualTo(TimeSpan.FromSeconds(10)));
        Assert.That(ddl.EffectiveRunFor("60s"), Is.EqualTo(TimeSpan.FromSeconds(60)));
        Assert.That(ddl.EffectiveDatabase("caraxes"), Is.EqualTo("caraxes"));
    }

    [Test]
    public void TemplatesFlipsAndRequirementsAreRead()
    {
        ScenarioSpec scenario = Read("""
              templates: { swap: 3, chain_view_unlocked: 1 }
              setting_flips: [ { at: 30s, hold: 5s, outcome: rollback } ]
              branch_every: 20s
              require: { commits_per_template: 2, kills: 1 }
              fail_on: [non-monotonic-unfenced]
            """);
        DdlSpec ddl = scenario.Ddl!;

        Assert.That(ddl.Templates, Is.EquivalentTo(new Dictionary<string, int> { ["swap"] = 3, ["chain_view_unlocked"] = 1 }));
        Assert.That(ddl.SettingFlips.Single().Outcome, Is.EqualTo("rollback"));
        Assert.That(ddl.EffectiveBranchEvery, Is.EqualTo(TimeSpan.FromSeconds(20)));
        Assert.That(ddl.Require.Kills, Is.EqualTo(1));
        Assert.That(ddl.FailsOn("non-monotonic-unfenced"), Is.True);
    }

    [TestCase("  templates: { nope: 1 }", "unknown ddl template 'nope'")]
    [TestCase("  templates: { swap: 0 }", "weight 0")]
    [TestCase("  migratorz: 2", "unknown ddl option 'ddl.migratorz'")]
    [TestCase("  object_kinds: [tbl]", "unknown ddl object kind 'tbl'")]
    [TestCase("  fail_on: [everything]", "unknown ddl finding class")]
    [TestCase("  rollback_percent: 90\n  abandon_percent: 20", "abandon_percent")]
    [TestCase("  setting_flips: [ { at: 30s, outcome: maybe } ]", "commit or rollback")]
    [TestCase("  chain_length: 1", "chain_length")]
    public void ABlockThatMakesNoSenseIsRefused(string ddl, string reason)
    {
        Exception? refused = Assert.Catch(() => Read(ddl));
        Assert.That(refused!.Message, Does.Contain(reason));
    }

    [Test]
    public void TheBlockIsRefusedWhenTransactionalDdlIsTurnedOff()
    {
        Exception? refused = Assert.Catch(() => Read("  migrators: 1", "  camusdb: { transactional_ddl_enabled: false }"));
        Assert.That(refused!.Message, Does.Contain("transactional_ddl_enabled: false"));
    }

    [Test]
    public void FunctionsAndTriggersNeedTheirSettings()
    {
        Exception? refused = Assert.Catch(() => Read("  object_kinds: [seq, fn]"));
        Assert.That(refused!.Message, Does.Contain("inline_functions_enabled"));

        refused = Assert.Catch(() => Read("  object_kinds: [trg]", "  camusdb: { inline_functions_enabled: true }"));
        Assert.That(refused!.Message, Does.Contain("inline_triggers_enabled"));

        Assert.DoesNotThrow(() => Read("  object_kinds: [fn, trg]", "  camusdb: { inline_functions_enabled: true, inline_triggers_enabled: true }"));
    }

    [Test]
    public void SharedIndexBuildsNeedTheBankTable()
    {
        Exception? refused = Assert.Catch(() => Read("  templates: { shared_index: 1 }", kind: "append"));
        Assert.That(refused!.Message, Does.Contain("shared_table"));

        Assert.DoesNotThrow(() => Read("  templates: { shared_index: 1 }\n  shared_table: append_keys\n  shared_column: k", kind: "append"));
    }

    [Test]
    public void AKillDdlTxnEventIsBuiltIntoItsFault()
    {
        ScenarioSpec scenario = Read("  migrators: 1", nemesis: """
            nemesis:
              events:
                - { at: 5s, fault: kill-ddl-txn, target: camus2, kill_wait_seconds: 9 }
            """);
        NemesisEvent e = scenario.Nemesis!.Events[0];

        Assert.That(e.KillWaitSeconds, Is.EqualTo(9));
        Assert.That(FaultFactory.Create(e, new NemesisContext(new Caraxes.Core.Cluster.HttpProbes())).Kind, Is.EqualTo("kill-ddl-txn"));

        Exception? refused = Assert.Catch(() => Read("  migrators: 1", nemesis: """
            nemesis:
              events:
                - { at: 5s, fault: kill, target: camus2, kill_wait_seconds: 9 }
            """));
        Assert.That(refused!.Message, Does.Contain("only meaningful for the kill-ddl-txn, pause-ddl-stager and edition-phase faults"));
    }

    [Test]
    public void APauseDdlStagerEventIsBuiltIntoItsFault()
    {
        ScenarioSpec scenario = Read("  migrators: 1", nemesis: """
            nemesis:
              events:
                - { at: 5s, fault: pause-ddl-stager, target: camus1, duration: 40s, kill_wait_seconds: 30 }
            """);
        NemesisEvent e = scenario.Nemesis!.Events[0];

        Assert.That(e.KillWaitSeconds, Is.EqualTo(30));
        IFault fault = FaultFactory.Create(e, new NemesisContext(new Caraxes.Core.Cluster.HttpProbes()));
        Assert.That(fault.Kind, Is.EqualTo("pause-ddl-stager"));
        Assert.That(fault.Healable, Is.True);
    }

    [Test]
    public void ConstraintKindsAndTheStageHoldAreReadAndChecked()
    {
        DdlSpec ddl = Read("  templates: { shared_constraint: 1 }\n  constraint_kinds: [nn]\n  stage_hold_ms: 2000").Ddl!;
        Assert.That(ddl.ConstraintKinds, Is.EqualTo(new[] { "nn" }));
        Assert.That(ddl.StageHoldMs, Is.EqualTo(2000));

        DdlSpec defaults = Read("  migrators: 1").Ddl!;
        Assert.That(defaults.ConstraintKinds, Is.EqualTo(new[] { "ck", "nn", "fk" }));
        Assert.That(defaults.StageHoldMs, Is.Zero);

        Exception? unknown = Assert.Catch(() => Read("  constraint_kinds: [uq]"));
        Assert.That(unknown!.Message, Does.Contain("unknown ddl constraint kind 'uq'"));

        Exception? empty = Assert.Catch(() => Read("  templates: { shared_constraint: 1 }\n  constraint_kinds: []"));
        Assert.That(empty!.Message, Does.Contain("'ddl.constraint_kinds' is empty"));

        Exception? negative = Assert.Catch(() => Read("  stage_hold_ms: -1"));
        Assert.That(negative!.Message, Does.Contain("stage_hold_ms"));
    }

    private static SqlAnswer Transactions(params (string Id, string Node, string Db, bool Holds)[] rows)
    {
        string json = JsonSerializer.Serialize(new
        {
            status = "ok",
            columns = new[] { "transaction_id", "node", "database_name", "holds_ddl_lock" }.Select(n => new { name = n }),
            rows = rows.Select(r => new object[] { r.Id, r.Node, r.Db, r.Holds }),
        });
        return SqlRest.Parse(json);
    }

    [Test]
    public void TheKillPrefersAHolderOnAnotherNode()
    {
        SqlAnswer show = Transactions(
            ("a-t1.1", "10.0.0.2:7070", "caraxes", true),
            ("b-t2.1", "10.0.0.3:7070", "caraxes", true),
            ("c-t3.1", "10.0.0.4:7070", "other", true),
            ("d-t4.1", "10.0.0.4:7070", "caraxes", false));

        Assert.That(KillDdlTxnFault.PickHolder(show, "caraxes", "10.0.0.2")?.Id, Is.EqualTo("b-t2.1"));
        Assert.That(KillDdlTxnFault.PickHolder(show, "caraxes", "10.0.0.3")?.Id, Is.EqualTo("a-t1.1"));
        Assert.That(KillDdlTxnFault.PickHolder(Transactions(("a-t1.1", "10.0.0.2:7070", "caraxes", true)), "caraxes", "10.0.0.2")?.Id, Is.EqualTo("a-t1.1"));
        Assert.That(KillDdlTxnFault.PickHolder(show, "nothing", "10.0.0.2"), Is.Null);
        Assert.That(KillDdlTxnFault.PickHolder(show, "caraxes", "10.0.0.2", new HashSet<string> { "b-t2.1" })?.Id, Is.EqualTo("a-t1.1"));
        Assert.That(KillDdlTxnFault.PickHolder(show, "caraxes", "10.0.0.2", new HashSet<string> { "a-t1.1", "b-t2.1" }), Is.Null);
    }

    private static SqlAnswer Refused(string code) => new(false, code, $"refused {code}", 0, [], []);

    private static readonly SqlAnswer Killed = new(true, "", "", 0, [], []);

    /// <summary>Runs one kill-ddl-txn against scripted answers (no holder once the script runs out) and returns its
    /// record and the statements it sent.</summary>
    private static async Task<(DdlKillRecord Record, List<string> Sent)> KillAsync(TimeSpan wait, params SqlAnswer[] answers)
    {
        Queue<SqlAnswer> script = new(answers);
        List<string> sent = [];
        NemesisContext context = new(new Caraxes.Core.Cluster.HttpProbes());
        KillDdlTxnFault fault = new(context, wait, (_, sql, _, _) =>
        {
            sent.Add(sql);
            return Task.FromResult(script.Count > 0 ? script.Dequeue() : Transactions());
        });

        await fault.InjectAsync(new Caraxes.Core.Cluster.NodePlan { Name = "camus2", Ip = "10.0.0.2" }, null!, CancellationToken.None);
        return (context.DdlKills.Single(), sent);
    }

    [TestCase("CADB0501")]
    [TestCase("CADB0566")]
    public async Task AKillThatCameAfterItsHolderEndedGoesOnToTheNextHolder(string code)
    {
        (DdlKillRecord record, List<string> sent) = await KillAsync(TimeSpan.FromSeconds(20),
            Transactions(("a-t1.1", "10.0.0.3:7070", "caraxes", true)),
            Refused(code),
            Transactions(("a-t1.1", "10.0.0.3:7070", "caraxes", true), ("b-t2.1", "10.0.0.4:7070", "caraxes", true)),
            Killed);

        Assert.That(sent, Is.EqualTo(new[] { "SHOW CLUSTER TRANSACTIONS", "KILL TRANSACTION 'a-t1.1'", "SHOW CLUSTER TRANSACTIONS", "KILL TRANSACTION 'b-t2.1'" }));
        Assert.That((record.Found, record.Killed, record.TxnId, record.HolderAddress, record.Code), Is.EqualTo((true, true, "b-t2.1", "10.0.0.4:7070", "")));
        Assert.That(record.Missed.Select(m => (m.TxnId, m.Code)), Is.EqualTo(new[] { ("a-t1.1", code) }));
        Assert.That(record.Inv, Is.GreaterThanOrEqualTo(record.Missed[0].Ok));
    }

    [Test]
    public async Task AKillWhoseRollbackIsPendingIsAKill()
    {
        (DdlKillRecord record, List<string> sent) = await KillAsync(TimeSpan.FromSeconds(20),
            Transactions(("a-t1.1", "10.0.0.3:7070", "caraxes", true)),
            Refused("CADB0568"));

        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That((record.Found, record.Killed, record.TxnId, record.Code), Is.EqualTo((true, true, "a-t1.1", "CADB0568")));
        Assert.That(record.Missed, Is.Empty);
    }

    [Test]
    public async Task AnyOtherRefusalEndsTheFault()
    {
        (DdlKillRecord record, List<string> sent) = await KillAsync(TimeSpan.FromSeconds(20),
            Transactions(("a-t1.1", "10.0.0.3:7070", "caraxes", true)),
            Refused("CADB0567"));

        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That((record.Found, record.Killed, record.TxnId, record.Code), Is.EqualTo((true, false, "a-t1.1", "CADB0567")));
        Assert.That(record.Missed, Is.Empty);
    }

    [Test]
    public async Task HoldersThatAllEndBeforeTheirKillKillNothing()
    {
        (DdlKillRecord record, List<string> sent) = await KillAsync(TimeSpan.FromMilliseconds(600),
            Transactions(("a-t1.1", "10.0.0.3:7070", "caraxes", true)),
            Refused("CADB0566"));

        Assert.That(sent.Count(s => s.StartsWith("KILL", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That((record.Found, record.Killed, record.TxnId), Is.EqualTo((false, false, "")));
        Assert.That(record.Missed.Select(m => m.TxnId), Is.EqualTo(new[] { "a-t1.1" }));
        Assert.That(record.Detail, Does.Contain("ended before its KILL"));
    }

    [TestCase("KILL TRANSACTION 'x'", "/execute-sql-ddl")]
    [TestCase("SET CLUSTER SETTING transactional_ddl_enabled = false", "/execute-sql-ddl")]
    [TestCase("  reset cluster setting x", "/execute-sql-ddl")]
    [TestCase("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", "/execute-sql-query")]
    [TestCase("SHOW CLUSTER TRANSACTIONS", "/execute-sql-query")]
    [TestCase("COMMENT ON TABLE t IS 'm1'", "/execute-sql-ddl")]
    [TestCase("INSERT INTO t (id) VALUES (1) RETURNING id", "/execute-sql-non-query")]
    public void StatementsTakeTheirRoute(string sql, string route) => Assert.That(SqlRest.RouteFor(sql), Is.EqualTo(route));

    [Test]
    public void AReturningAnswerCarriesItsRows()
    {
        SqlAnswer answer = SqlRest.Parse("""{"status":"ok","rows":1,"columns":[{"name":"tag","type":2}],"returningRows":[[42]]}""");

        Assert.That(answer.AffectedRows, Is.EqualTo(1));
        Assert.That(answer.Rows.Single()[0].GetInt64(), Is.EqualTo(42));
    }

    [Test]
    public void TheTemplatesEncodeTheirRegisters()
    {
        Assert.That(ChainViewTemplate.ParseList(""), Is.Empty);
        Assert.That(ChainViewTemplate.ParseList(",17,3,250"), Is.EqualTo(new long[] { 17, 3, 250 }));
        Assert.That(ChainColsTemplate.ParseColumns(["id", "c17", "c3", "cx", "c250"]), Is.EqualTo(new long[] { 17, 3, 250 }));
        Assert.That(SwapTemplate.Size(0), Is.EqualTo(5));
        Assert.That(SwapTemplate.Size(13), Is.EqualTo(3));
        Assert.That(DdlTemplate.InitialValue("rn:1"), Is.EqualTo(new DdlValue(true, 0, "0")));
        Assert.That(DdlTemplate.InitialValue("cf:9").Present, Is.False);
        Assert.That(DdlTemplate.IsChainSlot("cc:0:2"), Is.True);
        Assert.That(DdlTemplate.ChainExistsInitially("cv:1:0"), Is.True);
        Assert.That(DdlTemplate.ChainExistsInitially("cv:1:10"), Is.False);
    }

    [Test]
    public void EveryTemplateHasSetupAndProbes()
    {
        DdlSpec spec = new() { ObjectKinds = ["seq", "view", "fn", "trg"] };
        DdlRegistry registry = new();
        registry.NoteFillAttempt(4);
        foreach (string name in DdlSpec.TemplateNames)
        {
            DdlTemplate template = DdlTemplate.Create(name);
            Assert.That(template.Name, Is.EqualTo(name));
            Assert.That(() => template.Setup(spec).ToList(), Throws.Nothing);
            List<DdlProbe> probes = template.Probes(spec, registry, all: true).ToList();
            if (name != "shared_constraint")
                Assert.That(probes, Is.Not.Empty, name);
            Assert.That(probes.Select(p => p.Slot), Has.All.Not.Empty);
        }
    }
}
