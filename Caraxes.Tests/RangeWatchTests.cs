/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using NUnit.Framework;
using Caraxes.Core.Cluster;
using Caraxes.Core.Scenario;
using Caraxes.Core.Schema;

namespace Caraxes.Tests;

/// <summary>
/// <c>checks.require_split</c> must prove a split of the table the scenario is about. It used to accept any new
/// partition, and the nightly <c>append-split</c> arm passed on three nights on splits of the seeded accounts
/// table alone, which that workload never touches. These pin which table a split is credited to, what counts as
/// new, and that a table nobody could read is never graded as one that did not split.
/// </summary>
[TestFixture]
public sealed class RangeWatchTests
{
    private const string Append = "elle_append";

    private static readonly DateTime Base = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    private static RangeSample Sample(int second, params (string Table, TableRanges Ranges)[] tables)
        => new(Base.AddSeconds(second), tables.ToDictionary(t => t.Table, t => t.Ranges));

    private static TableRanges Ranges(params (string Relation, string Boundary)[] boundaries)
        => new(true, boundaries.ToDictionary(b => b.Boundary, b => b.Relation));

    // ---- The evidence ----

    [Test]
    public void ANewBoundaryIsASplitOfItsTable()
    {
        SplitEvidence evidence = RangeWatch.Evidence(
        [
            Sample(0, (Append, Ranges())),
            Sample(10, (Append, Ranges((Append, "1:2|r/a")))),
            Sample(20, (Append, Ranges((Append, "1:2|r/a"), ("elle_append@~pk", "1:2|i:x/b")))),
        ], [Append]);

        Assert.That(evidence.Found, Is.True);
        Assert.That(evidence.Format(), Does.Contain("elle_append split 2 time(s) (elle_append 1, elle_append@~pk 1)"));
    }

    /// <summary>The false pass of 2026-12-21: three partitions appeared, all from the accounts table.</summary>
    [Test]
    public void ASplitOfAnotherTableIsNotEvidence()
    {
        SplitEvidence evidence = RangeWatch.Evidence(
        [
            Sample(0, (Append, Ranges()), ("workload_accounts", Ranges())),
            Sample(30, (Append, Ranges()), ("workload_accounts", Ranges(("workload_accounts", "1:1|r/a")))),
        ], [Append]);

        Assert.That(evidence.Found, Is.False);
        Assert.That(evidence.Format(), Does.Contain("elle_append did not split"));
    }

    [Test]
    public void ABoundaryFromTheSeedingIsNotASplitOfTheRun()
    {
        TableRanges seeded = Ranges(("workload_accounts", "1:1|r/a"));

        SplitEvidence evidence = RangeWatch.Evidence(
            [Sample(0, ("workload_accounts", seeded)), Sample(10, ("workload_accounts", seeded))], ["workload_accounts"]);

        Assert.That(evidence.Found, Is.False);
    }

    /// <summary>The Elle tables are created by the measured invocation, after the first sample.</summary>
    [Test]
    public void ATableTheRunCreatesStartsWithNoBoundary()
    {
        SplitEvidence evidence = RangeWatch.Evidence(
        [
            Sample(0, (Append, TableRanges.Missing)),
            Sample(10, (Append, Ranges((Append, "1:2|r/a")))),
        ], [Append]);

        Assert.That(evidence.Found, Is.True);
    }

    [Test]
    public void ASplitThatLaterMergesAwayStillCounts_AndCountsOnce()
    {
        TableRanges split = Ranges((Append, "1:2|r/a"));

        SplitEvidence evidence = RangeWatch.Evidence(
        [
            Sample(0, (Append, Ranges())), Sample(10, (Append, split)), Sample(20, (Append, Ranges())), Sample(30, (Append, split)),
        ], [Append]);

        Assert.That(evidence.Tables.Single().Relations, Is.EqualTo(new[] { Append }));
    }

    /// <summary>A table whose first readable sample came late is graded from that sample: its boundaries may be
    /// older than the run, so they are not evidence.</summary>
    [Test]
    public void AnUnreadableFirstSampleIsNotAnEmptyBaseline()
    {
        TableRanges split = Ranges((Append, "1:2|r/a"));

        SplitEvidence evidence = RangeWatch.Evidence(
            [Sample(0), Sample(10, (Append, split)), Sample(20, (Append, split))], [Append]);

        Assert.That(evidence.Found, Is.False);
    }

    [Test]
    public void OneObservationReadsAsNotWatched_AndAMissingTableAsMissing()
    {
        SplitEvidence evidence = RangeWatch.Evidence(
            [Sample(0, (Append, Ranges()), ("t", TableRanges.Missing)), Sample(10, ("t", TableRanges.Missing))], [Append, "t"]);

        Assert.That(evidence.Found, Is.False);
        Assert.That(evidence.Format(), Does.Contain("elle_append not watched (1 observation(s)").And.Contain("t does not exist"));
    }

    // ---- The poller, against a script of answers ----

    private static ClusterPlan ThreeNodes() => ClusterPlan.FromSpec(ClusterSpecReader.Read("name: t\nnodes: 3"));

    private static SqlAnswer Rows(string[] columns, params object?[][] rows) => new(
        true, "", "", 0, columns, rows.Select(r => r.Select(v => JsonSerializer.SerializeToElement(v)).ToArray()).ToList());

    private static SqlAnswer Refused(string code) => new(false, code, "refused", 0, [], []);

    private static SqlAnswer Indexes(params string[] names) =>
        Rows(["Table", "Non_unique", "Key_name"], names.Select(n => new object?[] { Append, "0", n }).ToArray());

    private static SqlAnswer Spans(string relation, params string?[] starts) =>
        Rows(["relation", "key_space", "raw_start_key"], starts.Select(s => new object?[] { relation, "1:2|r", s }).ToArray());

    /// <summary>Runs the poller until <paramref name="ask"/> has seen the statements of one sample, then stops
    /// it, so the series is that sample and the final one.</summary>
    private static async Task<IReadOnlyList<RangeSample>> PollAsync(Func<NodePlan, string, int, SqlAnswer> ask)
    {
        using CancellationTokenSource stop = new();
        int sample = 0;
        RangePoller poller = new(ThreeNodes(), "caraxes", [Append], TimeSpan.FromMinutes(5), (node, sql, _) =>
        {
            try
            {
                return Task.FromResult(ask(node, sql, Volatile.Read(ref sample)));
            }
            catch (Exception e)
            {
                return Task.FromException<SqlAnswer>(e);
            }
        });

        Task run = poller.RunAsync(stop.Token);
        Assert.That(poller.Samples, Has.Count.EqualTo(1), "the script answers at once, so the first sample is complete");
        Interlocked.Increment(ref sample);
        stop.Cancel();
        await run;
        return poller.Samples;
    }

    /// <summary>The last sample is taken after the stop, so a split in the last interval is not missed.</summary>
    [Test]
    public async Task ASplitAfterTheLastIntervalSampleIsSeenByTheFinalOne()
    {
        IReadOnlyList<RangeSample> samples = await PollAsync((_, sql, sample) => sql switch
        {
            "SHOW INDEXES FROM elle_append" => sample == 0 ? Refused("CADB0011") : Indexes("~pk"),
            "SHOW RANGES FROM TABLE elle_append" => Spans(Append, null, "1:2|r/a"),
            "SHOW RANGES FROM INDEX elle_append@~pk" => Spans("elle_append@~pk", null, "1:2|i:x/b"),
            _ => throw new AssertionException($"unexpected statement: {sql}"),
        });

        SplitEvidence evidence = RangeWatch.Evidence(samples, [Append]);

        Assert.That(samples, Has.Count.EqualTo(2));
        Assert.That(samples[0].Tables[Append].Exists, Is.False);
        Assert.That(evidence.Tables.Single().Relations, Is.EquivalentTo(new[] { Append, "elle_append@~pk" }));
    }

    /// <summary>A node that lags does not hide an old boundary from the first sample: another node has it.</summary>
    [Test]
    public async Task TheBoundariesOfAllNodesAreJoined_AndADeadNodeIsSkipped()
    {
        IReadOnlyList<RangeSample> samples = await PollAsync((node, sql, sample) =>
        {
            if (node.Name == "camus1")
                throw new HttpRequestException("connection refused");
            if (sql.StartsWith("SHOW INDEXES", StringComparison.Ordinal))
                return Indexes();
            return node.Name == "camus2" && sample == 0 ? Spans(Append, [null]) : Spans(Append, null, "1:2|r/a");
        });

        Assert.That(samples[0].Tables[Append].RelationByBoundary.Keys, Is.EqualTo(new[] { "1:2|r/a" }));
        Assert.That(RangeWatch.Evidence(samples, [Append]).Found, Is.False);
    }

    /// <summary>An index that could not be read makes the node's answer partial. Used, it would make an old
    /// boundary of that index look new in the next sample.</summary>
    [Test]
    public async Task APartialAnswerIsNotAnObservation()
    {
        IReadOnlyList<RangeSample> samples = await PollAsync((_, sql, sample) => sql switch
        {
            "SHOW INDEXES FROM elle_append" => Indexes("~pk"),
            "SHOW RANGES FROM TABLE elle_append" => Spans(Append, [null]),
            _ => sample == 0 ? Refused("CADB0504") : Spans("elle_append@~pk", null, "1:2|i:x/b"),
        });

        Assert.That(samples[0].Tables, Is.Empty);
        Assert.That(RangeWatch.Evidence(samples, [Append]).Found, Is.False);
    }

    // ---- The scenario surface ----

    private static ScenarioSpec Spec(string workload, string checks) => ScenarioSpecReader.Read($$"""
        name: s
        cluster: { name: sc, key_range_sharding: true }
        workload: { {{workload}} }
        checks: { {{checks}} }
        """);

    [TestCase("kind: append, rows: 200", "elle_append")]
    [TestCase("kind: rw, rows: 200", "elle_rw_i64")]
    [TestCase("kind: rw, rows: 200, rw_key_type: string", "elle_rw_str")]
    [TestCase("kind: predicate, rows: 200", "elle_pred")]
    [TestCase("kind: tokens, rows: 200", "workload_tokens")]
    [TestCase("kind: bank, rows: 200", "workload_accounts")]
    [TestCase("kind: fanout, rows: 200, tables: 2", "workload_accounts_00,workload_accounts_01")]
    public void EachKindNamesTheTablesItsOperationsUse(string workload, string tables)
        => Assert.That(string.Join(",", Spec(workload, "require_split: true").Workload.OperationTables()), Is.EqualTo(tables));

    [Test]
    public void SplitTables_AreReadAndCloned_AndNeedRequireSplit()
    {
        ChecksSpec checks = Spec("kind: bank, rows: 200", "require_split: true, split_tables: [repro_marks]").Checks;
        Assert.That(checks.SplitTables, Is.EqualTo(new[] { "repro_marks" }));

        ChecksSpec clone = checks.Clone();
        clone.SplitTables.Add("t2");
        Assert.That(checks.SplitTables, Has.Count.EqualTo(1), "a matrix cell must not share the list");

        Assert.That(() => Spec("kind: bank, rows: 200", "split_tables: [repro_marks]"),
            Throws.TypeOf<ScenarioException>().With.Message.Contains("require_split"));
    }
}
