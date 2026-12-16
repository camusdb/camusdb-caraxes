/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Text.Json;
using Caraxes.Core.Cluster;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Editions;

/// <summary>The read of the cluster after the workload, and the result of the run.</summary>
public sealed partial class EditionsDriver
{
    /// <summary>
    /// With no load and every fault healed: ends a migration that the run left open, compares every node with the ledger,
    /// then runs two more migrations in each lane, a completion and a rollback with every change, and compares again. A
    /// lane that a fault damaged in a way that no read shows can still refuse the next migration.
    /// </summary>
    public async Task VerifyEndStateAsync(IReadOnlyList<NodePlan> live, CancellationToken cancellationToken)
    {
        Random rng = NewRandom();
        foreach (Lane lane in lanes)
        {
            lane.Phase = "end";
            try
            {
                using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                bound.CancelAfter(TimeSpan.FromSeconds(spec.ConvergeTimeoutSeconds * 2));
                await VerifyLaneAsync(lane, live, rng, bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Report(lane, "end-state", $"the checks after the run did not end in {spec.ConvergeTimeoutSeconds * 2} s");
            }
        }

        history.Flush();
    }

    private async Task VerifyLaneAsync(Lane lane, IReadOnlyList<NodePlan> live, Random rng, CancellationToken cancellationToken)
    {
        double start = Now();

        // An undecided COMMIT is settled by the next block; a live migration is completed.
        for (int attempt = 0; lane.Doubt is not null || lane.Current.Kind != EditionPhaseKind.Stable; attempt++)
        {
            if (lane.Current.Kind != EditionPhaseKind.Stable)
                await EndMigrationAsync(lane, lane.LiveRecord ?? new EditionMigrationRecord(), "complete", rng, CancellationToken.None, cancellationToken).ConfigureAwait(false);
            else
                await RunBlockAsync(lane, EditionPlan.Build(++lane.Gen, lane.Current.Edition, lane.Current.Shape, new HashSet<string> { "note" }), true, rng, cancellationToken).ConfigureAwait(false);
            if (attempt > 0)
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }

        // A thawed node can still run writes whose clients are gone; let them end.
        lane.Phase = "end";
        await Task.Delay(3000, cancellationToken).ConfigureAwait(false);
        await CompareAsync(lane, live, "after the run", cancellationToken).ConfigureAwait(false);

        IReadOnlySet<string> all = EditionsSpec.ChangeNames.ToHashSet(StringComparer.Ordinal);
        foreach (string ending in new[] { "complete", "rollback" })
        {
            double began = Now();
            EditionMigrationRecord? record = null;
            for (int attempt = 1; attempt <= 20 && record?.Block != "committed"; attempt++)
            {
                record = await RunBlockAsync(lane, EditionPlan.Build(++lane.Gen, lane.Current.Edition, lane.Current.Shape, all), false, rng, cancellationToken).ConfigureAwait(false);
                if (record.Block != "committed")
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }

            if (lane.Current.Kind == EditionPhaseKind.Stable)
            {
                Report(lane, "end-state", $"a migration without load did not commit in {(Now() - began) / 1000:0} s: {record?.Code} {record?.Detail}");
                return;
            }

            await EndMigrationAsync(lane, record!, ending, rng, CancellationToken.None, cancellationToken).ConfigureAwait(false);
            lane.Phase = "end";
            await CompareAsync(lane, live, $"after a {ending} without load", cancellationToken).ConfigureAwait(false);
            lock (findingsGate)
                result.EndState.Add($"{lane.Name}: a migration with every change and its {ending} without load took {(Now() - began) / 1000:0.0} s with its checks");
        }

        lock (findingsGate)
            result.EndState.Add($"{lane.Name}: checked on {live.Count} node(s) in {(Now() - start) / 1000:0.0} s, edition {lane.Current.Edition}");
    }

    private async Task<SqlAnswer?> FinalAsync(Lane lane, NodePlan node, string when, string sql, CancellationToken cancellationToken)
    {
        double start = Now();
        string last = "";
        while (Now() - start < spec.ConvergeTimeoutSeconds * 1000)
        {
            (SqlAnswer? answer, string code, string message) = await SendAsync(node, lane.Database, sql, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
            if (answer is not null)
                return answer;
            last = $"{code} {message}";
            if (!Retryable.Contains(code) && code is not (NoAnswer or "CADB0509"))
                break;
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        Report(lane, "end-state", $"{node.Name} {when}: {sql}: {last}");
        return null;
    }

    private async Task CompareAsync(Lane lane, IReadOnlyList<NodePlan> live, string when, CancellationToken cancellationToken)
    {
        EditionShape shape = lane.Current.Shape;
        foreach (NodePlan node in live)
        {
            string at = $"{node.Name} {when}";
            void Wrong(string message) => Report(lane, "end-state", $"{at}: {message}");

            if (await FinalAsync(lane, node, when, "SHOW EDITIONS", cancellationToken).ConfigureAwait(false) is { } editions)
            {
                int name = IndexOf(editions, "name"), state = IndexOf(editions, "state");
                List<string> bad = editions.Rows
                    .Select(r => (Name: SqlRest.Canonical(r[name]), State: SqlRest.Canonical(r[state])))
                    .Where(e => e.Name == lane.Current.Edition ? e.State != "Current" : e.State is not ("Retired" or "RolledBack"))
                    .Select(e => $"{e.Name} {e.State}").ToList();
                if (bad.Count > 0 || editions.Rows.All(r => SqlRest.Canonical(r[name]) != lane.Current.Edition))
                    Wrong($"edition {lane.Current.Edition} must be the only one in service: {string.Join(", ", bad)}");
            }

            if (await FinalAsync(lane, node, when, "SHOW TABLES", cancellationToken).ConfigureAwait(false) is { } tables)
            {
                List<string> found = tables.Rows.Select(r => SqlRest.Canonical(r[0])).Where(t => t.StartsWith("ed_", StringComparison.Ordinal) || t.Contains('#')).Order(StringComparer.Ordinal).ToList();
                List<string> expected = new[] { shape.Table, shape.Side }.Order(StringComparer.Ordinal).ToList();
                if (!found.Where(t => t != EditionShape.View).SequenceEqual(expected, StringComparer.Ordinal))
                    Wrong($"SHOW TABLES gives {string.Join(", ", found)}, expected {string.Join(", ", expected)}");
            }

            if (await FinalAsync(lane, node, when, $"SHOW CREATE TABLE {shape.Table}", cancellationToken).ConfigureAwait(false) is { } create)
            {
                string text = SqlRest.Canonical(create.Rows[0][1]);
                if (text.Contains('#'))
                    Wrong($"a hidden name is left in {text}");
                if (text.Contains("`amt` INT64", StringComparison.Ordinal) != shape.Scaled)
                    Wrong($"amt has the type of the other edition: {text}");
            }

            if (await FinalAsync(lane, node, when, $"SHOW INDEXES FROM {shape.Table}", cancellationToken).ConfigureAwait(false) is { } indexes)
            {
                int key = IndexOf(indexes, "Key_name");
                List<string> found = indexes.Rows.Select(r => SqlRest.Canonical(r[key])).Where(k => k != "~pk").Order(StringComparer.Ordinal).ToList();
                List<string> expected = new[] { EditionShape.AmountIndex, shape.WriteIndex }.Order(StringComparer.Ordinal).ToList();
                if (!found.SequenceEqual(expected, StringComparer.Ordinal))
                    Wrong($"the indexes are {string.Join(", ", found)}, expected {string.Join(", ", expected)}");
            }

            await CompareRowsAsync(lane, node, shape, when, Wrong, cancellationToken).ConfigureAwait(false);

            if (sideRows.TryGetValue((lane.Name, shape.Side), out var side)
                && await FinalAsync(lane, node, when, $"SELECT id FROM {shape.Side}", cancellationToken).ConfigureAwait(false) is { } sideAnswer)
            {
                HashSet<long> present = sideAnswer.Rows.Select(r => r[0].GetInt64()).ToHashSet();
                int missing = side.Keys.Count(k => !present.Contains(k));
                if (missing > 0)
                    Wrong($"{missing} acknowledged row(s) of {shape.Side} are missing");
            }
        }
    }

    private async Task CompareRowsAsync(Lane lane, NodePlan node, EditionShape shape, string when, Action<string> wrong, CancellationToken cancellationToken)
    {
        string via = $"{node.Name} {when}";
        double inv = Now();
        if (await FinalAsync(lane, node, when, $"SELECT * FROM {shape.Table}", cancellationToken).ConfigureAwait(false) is not { } table)
            return;

        EditionRequest request = new(null, shape.Table, []);
        if (CheckRows(lane, request, table, whole: true, via, inv, Now()) is not { } rows)
            return;
        lane.Ledger.ReadAll(rows, inv, Now(), via);

        int id = IndexOf(table, "id"), w = IndexOf(table, "w"), cnt = IndexOf(table, "cnt"), bal = IndexOf(table, "bal");
        Dictionary<long, (long W, long Cnt)> final = table.Rows
            .GroupBy(r => r[id].GetInt64()).ToDictionary(g => g.Key, g => (g.First()[w].GetInt64(), g.First()[cnt].GetInt64()));
        lane.Ledger.Final(final, via);
        long sum = table.Rows.Sum(r => r[bal].GetInt64());
        if (sum != spec.Rows * Balance)
            Report(lane, "sum-mismatch", $"the rows sum to {sum}, expected {spec.Rows * Balance} ({via})");

        foreach ((string name, string sql) in new[]
                 {
                     (EditionShape.AmountIndex, $"SELECT id, w, amt FROM {shape.Table}@{{FORCE_INDEX={EditionShape.AmountIndex}}} WHERE amt >= 0"),
                     (shape.WriteIndex, $"SELECT id, w, amt FROM {shape.Table}@{{FORCE_INDEX={shape.WriteIndex}}} WHERE w >= 0"),
                     (EditionShape.View, $"SELECT id, w, amt FROM {EditionShape.View}"),
                 })
        {
            if (await FinalAsync(lane, node, when, sql, cancellationToken).ConfigureAwait(false) is not { } answer)
                continue;
            if (CheckRows(lane, new EditionRequest(null, name == EditionShape.View ? name : shape.Table, []), answer, whole: false, $"{name} on {via}", inv, Now()) is not { } entries)
                continue;
            int different = entries.Count(e => !final.TryGetValue(e.Key, out (long W, long Cnt) row) || row.W != e.W);
            if (different > 0 || entries.Count != final.Count)
                Report(lane, "index-mismatch", $"{name} gives {entries.Count} rows for {final.Count}, {different} of them different ({via})");
        }
    }

    private static double? Percentile(IReadOnlyCollection<double> values, double p)
    {
        if (values.Count == 0)
            return null;
        double[] sorted = values.Order().ToArray();
        return Math.Round(sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1 < 0 ? 0 : (int)Math.Ceiling(p * sorted.Length) - 1)], 1);
    }

    /// <summary>The verdict, with the coverage that the scenario requires.</summary>
    public EditionsResult BuildResult()
    {
        foreach (Lane lane in lanes)
            if (spec.MaxStallSeconds > 0 && lane.LongestStall > spec.MaxStallSeconds * 1000 && !result.ViolationCounts.ContainsKey("stall"))
                Report(lane, "stall", $"no write was acknowledged for {lane.LongestStall / 1000:0.0} s ({lane.LongestStallAt}); the limit is {spec.MaxStallSeconds} s");

        List<EditionMigrationRecord> all;
        lock (migrations)
            result.MigrationList = migrations.ToList();

        // The migrations after the load are a check, not coverage.
        all = result.MigrationList.Where(m => m.Begin <= loadEnd).ToList();

        lock (findingsGate)
        {
            result.Lanes = lanes.Count;
            result.Migrations = all.Count;
            result.Committed = all.Count(m => m.Block == "committed");
            result.Completed = all.Count(m => m is { EndOk: not null, Ending: "complete" or "complete_clean" });
            result.RolledBack = all.Count(m => m is { EndOk: not null, Ending: "rollback" });
            result.BlocksRolledBack = all.Count(m => m.Block == "rolled-back");
            result.BlocksRefused = all.Count(m => m.Block == "refused");
            result.Deadlines = all.Count(m => m.Deadline);
            result.UnknownCommits = all.Count(m => m.CommitInv is not null && m.CommitOk is null && !(m.Block == "refused"));
            result.Resumed = all.Count(m => m.EndAttempts > 1 && m.EndCodes.Any(c => c != "CADB0859"));
            IReadOnlyList<EditionMeeting> meetings = Gate.Meetings;
            result.PhaseFaults = meetings.Count(m => m.InjectOk is not null);
            result.PhaseHits = meetings.Count(m => m.Hit);
            result.PhaseHitsByPhase = meetings.Where(m => m.Hit).GroupBy(m => m.Phase).ToDictionary(g => g.Key, g => g.Count());
            result.BlockCodes = all.Where(m => m.Code.Length > 0).GroupBy(m => m.Code).ToDictionary(g => g.Key, g => g.Count());
            result.EndingCodes = all.SelectMany(m => m.EndCodes).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
            result.WritesCommitted = lanes.Sum(l => l.Ledger.Committed);
            result.WritesUnknown = lanes.Sum(l => l.Ledger.Unknown);
            result.RowsChecked = Interlocked.Read(ref rowsChecked);
            result.ReadsByGroup = readsByGroup.OrderBy(r => r.Key).ToDictionary(r => r.Key, r => r.Value);
            result.ExplainedRefusals = explained.OrderBy(r => r.Key).ToDictionary(r => r.Key, r => r.Value);
            result.TransientAnswers = transient.OrderBy(r => r.Key).ToDictionary(r => r.Key, r => r.Value);

            Lane slowest = lanes.MaxBy(l => l.LongestStall)!;
            result.LongestWriteStallSeconds = Math.Round(slowest.LongestStall / 1000, 1);
            result.LongestWriteStallAt = slowest.LongestStallAt;

            List<double> commits = all.Where(m => m.CommitOk is not null).Select(m => m.CommitOk!.Value - m.CommitInv!.Value).ToList();
            List<double> endings = all.Where(m => m.EndOk is not null).Select(m => m.EndOk!.Value - m.EndInv!.Value).ToList();
            List<double> fills = all.SelectMany(m => m.StatementMs).Where(s => s.Key is "add" or "type").Select(s => s.Value).ToList();
            (result.CommitP50Ms, result.CommitMaxMs) = (Percentile(commits, 0.5), Percentile(commits, 1));
            (result.EndingP50Ms, result.LongestEndingSeconds) = (Percentile(endings, 0.5), Math.Round((Percentile(endings, 1) ?? 0) / 1000, 1));
            (result.FillP50Ms, result.FillMaxMs) = (Percentile(fills, 0.5), Percentile(fills, 1));
            result.Latencies = latencies.OrderBy(l => l.Key.Operation).ThenBy(l => l.Key.Phase)
                .Select(l => new EditionLatency(l.Key.Phase, l.Key.Operation, l.Value.Count, Percentile(l.Value, 0.5)!.Value, Percentile(l.Value, 0.95)!.Value,
                    Percentile(l.Value, 0.99)!.Value, Percentile(l.Value, 1)!.Value)).ToList();

            result.Vacuous.Clear();
            void Need(string what, long have, long need)
            {
                if (have < need)
                    result.Vacuous.Add($"{have} {what}, {need} required");
            }

            Need("completed migration(s)", result.Completed, spec.Require.Completed);
            Need("migration(s) rolled back", result.RolledBack, spec.Require.RolledBack);
            Need("edition-phase fault(s) inside their phase", result.PhaseHits, spec.Require.PhaseHits);
            Need("completion(s) or rollback(s) resumed after a fault", result.Resumed, spec.Require.Resumed);
            Need("COMMIT(s) without an answer", result.UnknownCommits, spec.Require.UnknownCommits);
            foreach (string group in new[] { "previous", "none", "new" })
                Need($"read(s) by the group '{group}'", result.ReadsByGroup.GetValueOrDefault(group), spec.Require.ReadsPerGroup);
            foreach (EditionMeeting meeting in meetings)
                history.Add(new { t = "meeting", meeting.Phase, meeting.Lane, runner = meeting.Runner.Name, meeting.Victim, meeting.InjectInv, meeting.InjectOk, meeting.StatementInv, meeting.StatementEnd, meeting.Hit, meeting.Statement });
            history.Flush();
            return result;
        }
    }
}
