/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Collections.Concurrent;
using System.Text.Json;
using Caraxes.Core.Cluster;
using Caraxes.Core.Ddl;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Editions;

/// <summary>The clients of a lane: what they send, and the checks of each answer.</summary>
public sealed partial class EditionsDriver
{
    /// <summary>A client of one group: the edition it names (null: none) and the names it knows.</summary>
    private readonly record struct Choice(string Group, string? Edition, EditionShape Shape);

    private readonly ConcurrentDictionary<(string Lane, string Table), ConcurrentDictionary<long, bool>> sideRows = new();

    /// <summary>
    /// Draws the group of the next statement. A few statements come from a client that names an edition which left
    /// service, or one whose block has not committed: the lane must refuse them.
    /// </summary>
    private static Choice Pick(Lane lane, Random rng, bool writes)
    {
        IReadOnlyList<EditionSpan> open = lane.Timeline.OpenSpans();
        EditionSpan span = open[rng.Next(open.Count)];
        int roll = rng.Next(100);

        if (roll < 3 && lane.Retired is { } retired)
            return new Choice("retired", retired.Edition, retired.Shape);

        // Also while the completion runs, when the state with the new edition alone is possible.
        if (lane.OnlyNew)
            return span.NewShape is { } shape ? new Choice("new", span.NewEdition, shape) : new Choice("new", span.Edition, span.Shape);

        if (span.Kind == EditionPhaseKind.Stable)
        {
            if (roll < 5 && lane.Upcoming is { } upcoming)
                return new Choice("early", upcoming.Edition, upcoming.Shape);
            return roll < 55 ? new Choice("none", null, span.Shape) : new Choice("current", span.Edition, span.Shape);
        }

        if (span.Kind == EditionPhaseKind.Closed)
            return roll < 75 ? new Choice("new", span.NewEdition, span.NewShape!)
                : roll < 88 ? new Choice("previous", span.Edition, span.Shape)
                : new Choice("none", null, span.Shape);

        // A request with no edition finds the new name of a renamed table too. Reads only: such a write computes the USING
        // columns as the previous edition does, and refuses a value for them.
        if (roll < 8 && !writes)
            return new Choice("none", null, span.NewShape!);
        return roll < 38 ? new Choice("previous", span.Edition, span.Shape)
            : roll < 62 ? new Choice("none", null, span.Shape)
            : new Choice("new", span.NewEdition, span.NewShape!);
    }

    /// <summary>Compares an answer with the states that were possible while the request ran.</summary>
    /// <param name="boundAt">For a later statement of a transaction: when its first statement answered.</param>
    private void Judge(Lane lane, string operation, NodePlan node, Choice choice, EditionRequest request, string code, string message, double inv, double ok, double? boundAt = null)
    {
        string Who() => $"{operation} of {(choice.Edition is null ? "no edition" : $"edition {choice.Edition}")} ({choice.Group}) on {request.Object} at {node.Name}";

        if (code.Length == 0)
        {
            if (lane.Timeline.ShapesOf(request, inv, ok).Count == 0)
                Report(lane, "wrong-edition", $"{Who()} was accepted; possible states: {lane.Timeline.Describe(inv, ok)}");
        }
        else if (EditionTimeline.IsEditionCode(code))
        {
            if (lane.Timeline.Explains(code, request, inv, ok)
                || (boundAt is double firstOk && lane.Timeline.ExplainsBound(code, request, inv, firstOk, ok)))
                explained.AddOrUpdate(code, 1, (_, n) => n + 1);
            else if (lane.Timeline.CrossesCommit(request, inv, ok))
                Report(lane, "commit-crossing", $"{Who()} was refused {code} '{message}' while a block committed, and its names are right before and after; possible states: {lane.Timeline.Describe(inv, ok)}");
            else
                Report(lane, "wrong-edition", $"{Who()} was refused {code} '{message}'; possible states: {lane.Timeline.Describe(inv, ok)}");
        }
        else if (code == "CADB0857" && lane.Timeline.ExplainsValueRefusal(request, inv, ok))
        {
            explained.AddOrUpdate(code, 1, (_, n) => n + 1);
        }
        else if (code == "CADB0857")
        {
            Report(lane, "expression-failure", $"{Who()}: {message}");
        }
        else if (Retryable.Contains(code) || code is NoAnswer or "CADB0509")
        {
            transient.AddOrUpdate(code, 1, (_, n) => n + 1);
        }
        else
        {
            Report(lane, $"code-{code}", $"{Who()}: {message}", graded: false);
        }
    }

    private async Task<(SqlAnswer? Answer, string Code, double Inv, double Ok)> AskAsync(
        Lane lane, string operation, NodePlan node, Choice choice, EditionRequest request, string sql, CancellationToken abort)
    {
        string phase = lane.Phase;
        double inv = Now();
        (SqlAnswer? answer, string code, string message) = await SendAsync(node, lane.Named(choice.Edition), sql, statementTimeout, abort).ConfigureAwait(false);
        double ok = Now();
        Judge(lane, operation, node, choice, request, code, message, inv, ok);
        if (answer is not null)
            latencies.GetOrAdd((phase, operation), _ => []).Add(ok - inv);
        return (answer, code, inv, ok);
    }

    private static EditionWriteOutcome OutcomeOf(SqlAnswer? answer, string code) =>
        answer is not null ? answer.AffectedRows > 0 ? EditionWriteOutcome.Committed : EditionWriteOutcome.Refused
        : Retryable.Contains(code) || EditionTimeline.IsEditionCode(code) || code is "CADB0857" or "CADB0300" ? EditionWriteOutcome.Refused
        : EditionWriteOutcome.Unknown;

    private void LogWrite(Lane lane, EditionWrite write) =>
        history.Add(new
        {
            t = write.Delete ? "delete" : write.Old == 0 ? "insert" : "write", lane = lane.Name, key = write.Key, old = write.Old, w = write.W,
            via = write.Via, inv = Math.Round(write.Inv, 1), ok = write.Ok is double ok ? Math.Round(ok, 1) : (double?)null, outcome = write.Outcome.ToString(),
        });

    private static string Via(Choice choice, NodePlan node) => $"{choice.Group}{(choice.Edition is null ? "" : $" {choice.Edition}")} at {node.Name}";

    private async Task WriterAsync(Lane lane, CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        while (!stop.IsCancellationRequested)
        {
            int roll = rng.Next(100);
            bool answered;
            try
            {
                answered = roll switch
                {
                    < 50 => await ReplaceAsync(lane, rng, abort).ConfigureAwait(false),
                    < 66 => await BumpAsync(lane, rng, abort).ConfigureAwait(false),
                    < 80 => await TransferAsync(lane, rng, abort).ConfigureAwait(false),
                    < 89 => await InsertAsync(lane, rng, abort).ConfigureAwait(false),
                    < 97 => await DeleteAsync(lane, rng, abort).ConfigureAwait(false),
                    _ => await SideAsync(lane, rng, abort).ConfigureAwait(false),
                };
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                return;
            }

            await DelayAsync(answered ? spec.WriterPauseMs : 100, stop).ConfigureAwait(false);
        }
    }

    /// <summary>Half of the statements go to a twentieth of the rows, so that groups meet on one row.</summary>
    private long PickRow(Random rng) => rng.Next(2) == 0 ? rng.Next(1, Math.Max(2, spec.Rows / 20)) : rng.Next(1, spec.Rows + 1);

    /// <summary>Reads one row through a group and checks it. The version is null when the read got no row.</summary>
    private async Task<(bool Answered, long? W)> ReadRowAsync(Lane lane, long key, Random rng, CancellationToken abort, NodePlan? at = null)
    {
        NodePlan node = at ?? PickNode(rng);
        Choice choice = Pick(lane, rng, writes: false);
        EditionRequest request = new(choice.Edition, choice.Shape.Table, []);
        (SqlAnswer? answer, string code, double inv, double ok) = await AskAsync(
            lane, "point read", node, choice, request, $"SELECT * FROM {choice.Shape.Table} WHERE id = {key}", abort).ConfigureAwait(false);
        if (answer is null)
            return (code != NoAnswer, null);

        string via = Via(choice, node);
        readsByGroup.AddOrUpdate(choice.Group, 1, (_, n) => n + 1);
        if (answer.Rows.Count == 0)
        {
            if (!lane.Ledger.MayBeAbsent(key, inv, ok))
                Report(lane, "missing-row", $"row {key} not found by a point read ({via})");
            return (true, null);
        }

        if (answer.Rows.Count > 1)
            Report(lane, "duplicate-row", $"a point read of row {key} returned {answer.Rows.Count} rows ({via})");
        List<(long Key, long W)>? rows = CheckRows(lane, request, answer, whole: true, via, inv, ok);
        if (rows is null)
            return (true, null);
        if (rows[0].Key != key)
            Report(lane, "garbage", $"a point read of row {key} returned row {rows[0].Key} ({via})");
        lane.Ledger.Read(rows[0].Key, rows[0].W, inv, ok, via);
        return (true, rows[0].W);
    }

    /// <summary>Checks the columns and values of the rows against the shapes that the answer may have. All the rows of one
    /// answer must have one shape. Returns the ids and versions, or null when the rows make no sense.</summary>
    private List<(long Key, long W)>? CheckRows(Lane lane, EditionRequest request, SqlAnswer answer, bool whole, string via, double inv, double ok)
    {
        IReadOnlyList<EditionShape> shapes = lane.Timeline.ShapesOf(request, inv, ok);
        if (shapes.Count == 0 || answer.Rows.Count == 0)
            return shapes.Count == 0 ? null : [];

        Interlocked.Add(ref rowsChecked, answer.Rows.Count);
        string? wrong = null;
        foreach (EditionShape shape in shapes)
        {
            string? mismatch = null;
            foreach (JsonElement[] row in answer.Rows)
                if ((mismatch = shape.Mismatch(answer.Columns, row, whole)) is not null)
                    break;
            if (mismatch is null)
            {
                int id = IndexOf(answer, "id"), w = IndexOf(answer, "w");
                return answer.Rows.Select(r => (r[id].GetInt64(), r[w].GetInt64())).ToList();
            }

            wrong ??= mismatch;
        }

        // Whole rows of the new edition, for a client that must get the previous one.
        bool ofNew = lane.Timeline.Possible(inv, ok).Any(s => s.NewShape is { } other && answer.Rows.All(r => other.Mismatch(answer.Columns, r, whole) is null));
        string cls = !ofNew ? "garbage"
            : lane.Timeline.CrossesCommit(request, inv, ok) ? "commit-crossing"
            : request.Object == EditionShape.View ? "other-edition-view" : "garbage";
        Report(lane, cls, $"{request.Object} through {via}{(ofNew ? " gives rows of the new edition" : "")}: {wrong}; possible states: {lane.Timeline.Describe(inv, ok)}");
        return null;
    }

    private static int IndexOf(SqlAnswer answer, string column)
    {
        for (int i = 0; i < answer.Columns.Count; i++)
            if (string.Equals(answer.Columns[i], column, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    /// <summary>Reads a row through one group and replaces its version through another one.</summary>
    private async Task<bool> ReplaceAsync(Lane lane, Random rng, CancellationToken abort)
    {
        long key = rng.Next(10) == 0 ? lane.Ledger.PickInserted(rng) ?? PickRow(rng) : PickRow(rng);
        (bool answered, long? read) = await ReadRowAsync(lane, key, rng, abort).ConfigureAwait(false);
        if (read is not long old)
            return answered;

        NodePlan node = PickNode(rng);
        Choice choice = Pick(lane, rng, writes: true);
        EditionShape shape = choice.Shape;
        EditionWrite write = lane.Ledger.Start(key, old, Now(), Via(choice, node));
        string where = rng.Next(5) == 0 ? $"w = {old}" : $"id = {key} AND w = {old}";
        (SqlAnswer? answer, string code, _, double ok) = await AskAsync(
            lane, "replace", node, choice, new EditionRequest(choice.Edition, shape.Table, ["w", "amt", shape.Note, shape.Extra]),
            $"UPDATE {shape.Table} SET {shape.Assignments(write.W)} WHERE {where}", abort).ConfigureAwait(false);
        lane.Ledger.End(write, OutcomeOf(answer, code), ok);
        LogWrite(lane, write);

        if (answer is null)
            return code != NoAnswer;
        if (answer.AffectedRows > 0)
        {
            lane.NoteCommit(ok);
            if (answer.AffectedRows > 1)
                Report(lane, "garbage", $"a write of the one version {old} of row {key} changed {answer.AffectedRows} rows ({write.Via}, WHERE {where})");
            return true;
        }

        // A version never comes back. If the row still has the old one, it had it when the write looked.
        (_, long? after) = await ReadRowAsync(lane, key, rng, abort).ConfigureAwait(false);
        if (after == old)
            Report(lane, "missed-row", $"row {key}: a write found no version {old} ({write.Via}, WHERE {where}), and the row had it before and after");
        return true;
    }

    private async Task<bool> BumpAsync(Lane lane, Random rng, CancellationToken abort)
    {
        long key = PickRow(rng);
        NodePlan node = PickNode(rng);
        Choice choice = Pick(lane, rng, writes: true);
        (SqlAnswer? answer, string code, _, double ok) = await AskAsync(
            lane, "increment", node, choice, new EditionRequest(choice.Edition, choice.Shape.Table, ["cnt"]),
            $"UPDATE {choice.Shape.Table} SET cnt = cnt + 1 WHERE id = {key}", abort).ConfigureAwait(false);
        switch (OutcomeOf(answer, code))
        {
            case EditionWriteOutcome.Committed:
                lane.Ledger.Bump(key, acked: true);
                lane.NoteCommit(ok);
                break;
            case EditionWriteOutcome.Unknown:
                lane.Ledger.Bump(key, acked: false);
                break;
            default:
                if (answer is not null)
                    Report(lane, "missed-row", $"an increment of row {key} changed no row ({Via(choice, node)})");
                break;
        }

        return code != NoAnswer;
    }

    /// <summary>Moves an amount between two rows in an explicit transaction, sometimes slowly, so that a migration step can
    /// come between its statements. The sum over the table never changes.</summary>
    private async Task<bool> TransferAsync(Lane lane, Random rng, CancellationToken abort)
    {
        long from = PickRow(rng), to = PickRow(rng);
        if (from == to)
            return true;
        NodePlan node = PickNode(rng);
        Choice choice = Pick(lane, rng, writes: true);
        // Every request of the transaction has the same database@edition name, as from a client with one connection
        // string. The begin and the end ignore the edition; the statements select it.
        if (await BeginAsync(node, lane.Named(choice.Edition), abort).ConfigureAwait(false) is not DdlTxnHandle txn)
            return false;

        EditionRequest request = new(choice.Edition, choice.Shape.Table, ["bal"]);
        string phase = lane.Phase;
        double inv = Now();
        double? boundAt = null;
        foreach ((long id, string change) in new[] { (from, "- 1"), (to, "+ 1") })
        {
            (SqlAnswer? answer, string code, string message) = await SendAsync(
                txn, $"UPDATE {choice.Shape.Table} SET bal = bal {change} WHERE id = {id}", statementTimeout, abort).ConfigureAwait(false);
            Judge(lane, "transfer", node, choice, request, code, message, inv, Now(), boundAt);
            boundAt ??= Now();
            if (answer is null)
            {
                await RollbackQuietlyAsync(txn).ConfigureAwait(false);
                return code != NoAnswer;
            }

            if (answer.AffectedRows != 1)
                Report(lane, "missed-row", $"a transfer changed {answer.AffectedRows} rows with id {id} ({Via(choice, node)})");
            if (id == from && rng.Next(3) == 0)
                await Task.Delay(rng.Next(50, 800), abort).ConfigureAwait(false);
        }

        try
        {
            SqlAnswer commit = await client.CommitAsync(txn, statementTimeout, abort).ConfigureAwait(false);
            double ok = Now();
            if (commit.Ok)
            {
                lane.NoteCommit(ok);
                latencies.GetOrAdd((phase, "transfer"), _ => []).Add(ok - inv);
            }
            else if (commit.Code == "CADB0501")
            {
                transient.AddOrUpdate(commit.Code, 1, (_, n) => n + 1);
            }
            else
            {
                Judge(lane, "transfer COMMIT", node, choice, request, commit.Code, commit.Message, inv, ok, boundAt);
                if (commit.Code != "CADB0509")
                    await RollbackQuietlyAsync(txn).ConfigureAwait(false);
            }

            return true;
        }
        catch (DdlNoAnswerException)
        {
            transient.AddOrUpdate(NoAnswer, 1, (_, n) => n + 1);
            return false;
        }
    }

    private async Task<bool> InsertAsync(Lane lane, Random rng, CancellationToken abort)
    {
        NodePlan node = PickNode(rng);
        Choice choice = Pick(lane, rng, writes: true);
        EditionShape shape = choice.Shape;
        EditionWrite write = lane.Ledger.Start(lane.Ledger.NewKey(), 0, Now(), Via(choice, node));
        (SqlAnswer? answer, string code, _, double ok) = await AskAsync(
            lane, "insert", node, choice, new EditionRequest(choice.Edition, shape.Table, ["w", "amt", shape.Note, shape.Extra]),
            shape.InsertSql([(write.Key, write.W)], 0), abort).ConfigureAwait(false);
        lane.Ledger.End(write, OutcomeOf(answer, code), ok);
        LogWrite(lane, write);
        if (answer is not null)
            lane.NoteCommit(ok);
        return code != NoAnswer;
    }

    private async Task<bool> DeleteAsync(Lane lane, Random rng, CancellationToken abort)
    {
        if (lane.Ledger.PickInserted(rng) is not long key)
            return true;
        (bool answered, long? read) = await ReadRowAsync(lane, key, rng, abort).ConfigureAwait(false);
        if (read is not long old)
            return answered;

        NodePlan node = PickNode(rng);
        Choice choice = Pick(lane, rng, writes: true);
        EditionWrite write = lane.Ledger.Start(key, old, Now(), Via(choice, node), delete: true);
        (SqlAnswer? answer, string code, _, double ok) = await AskAsync(
            lane, "delete", node, choice, new EditionRequest(choice.Edition, choice.Shape.Table, ["w"]),
            $"DELETE FROM {choice.Shape.Table} WHERE id = {key} AND w = {old}", abort).ConfigureAwait(false);
        lane.Ledger.End(write, OutcomeOf(answer, code), ok);
        LogWrite(lane, write);
        if (answer?.AffectedRows > 0)
            lane.NoteCommit(ok);
        return code != NoAnswer;
    }

    /// <summary>Writes a row of the table that one edition has and the other one does not.</summary>
    private async Task<bool> SideAsync(Lane lane, Random rng, CancellationToken abort)
    {
        NodePlan node = PickNode(rng);
        Choice choice = Pick(lane, rng, writes: true);
        long id = Interlocked.Increment(ref sideId);
        (SqlAnswer? answer, string code, _, _) = await AskAsync(
            lane, "side insert", node, choice, new EditionRequest(choice.Edition, choice.Shape.Side, []),
            $"INSERT INTO {choice.Shape.Side} (id, v) VALUES ({id}, {id})", abort).ConfigureAwait(false);
        if (OutcomeOf(answer, code) == EditionWriteOutcome.Committed)
            sideRows.GetOrAdd((lane.Name, choice.Shape.Side), _ => new())[id] = true;
        return code != NoAnswer;
    }

    private long sideId;

    private async Task ReaderAsync(Lane lane, NodePlan node, CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        while (!stop.IsCancellationRequested)
        {
            int roll = rng.Next(100);
            bool answered;
            try
            {
                answered = roll switch
                {
                    < 20 => (await ReadRowAsync(lane, PickRow(rng), rng, abort, node).ConfigureAwait(false)).Answered,
                    < 45 => await SumAsync(lane, node, rng, abort).ConfigureAwait(false),
                    < 65 => await IndexCountsAsync(lane, node, rng, abort).ConfigureAwait(false),
                    < 80 => await ViewRowAsync(lane, node, rng, abort).ConfigureAwait(false),
                    < 88 => await ReadManyAsync(lane, node, rng, "table scan", abort).ConfigureAwait(false),
                    < 96 => await ReadManyAsync(lane, node, rng, "index scan", abort).ConfigureAwait(false),
                    _ => await ReadManyAsync(lane, node, rng, "view scan", abort).ConfigureAwait(false),
                };
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                return;
            }

            await DelayAsync(answered ? spec.ReaderPauseMs : 200, stop).ConfigureAwait(false);
        }
    }

    private async Task<bool> SumAsync(Lane lane, NodePlan node, Random rng, CancellationToken abort)
    {
        Choice choice = Pick(lane, rng, writes: false);
        (SqlAnswer? answer, string code, double inv, double ok) = await AskAsync(
            lane, "sum", node, choice, new EditionRequest(choice.Edition, choice.Shape.Table, ["bal"]),
            $"SELECT SUM(bal) AS s, COUNT(*) AS n FROM {choice.Shape.Table}", abort).ConfigureAwait(false);
        if (answer is null)
            return code != NoAnswer;

        readsByGroup.AddOrUpdate(choice.Group, 1, (_, n) => n + 1);
        long sum = answer.Rows[0][0].GetInt64();
        CheckCount(lane, answer.Rows[0][1].GetInt64(), inv, ok, $"COUNT(*) through {Via(choice, node)}");
        if (sum != spec.Rows * Balance)
            Report(lane, "sum-mismatch", $"SUM(bal) = {sum} through {Via(choice, node)}, expected {spec.Rows * Balance}");
        return true;
    }

    private void CheckCount(Lane lane, long count, double inv, double ok, string via)
    {
        (long min, long max) = lane.Ledger.CountBounds(inv, ok);
        if (count < min || count > max)
            Report(lane, "count-mismatch", $"{via} = {count}, expected {min} to {max}");
    }

    private async Task<bool> IndexCountsAsync(Lane lane, NodePlan node, Random rng, CancellationToken abort)
    {
        Choice choice = Pick(lane, rng, writes: false);
        string table = choice.Shape.Table;
        (SqlAnswer? answer, string code, double inv, double ok) = await AskAsync(
            lane, "index count", node, choice, new EditionRequest(choice.Edition, table, [EditionShape.AmountIndex, choice.Shape.WriteIndex]),
            $"SELECT (SELECT COUNT(*) FROM {table}@{{FORCE_INDEX={EditionShape.AmountIndex}}} WHERE amt >= 0) AS a, " +
            $"(SELECT COUNT(*) FROM {table}@{{FORCE_INDEX={choice.Shape.WriteIndex}}} WHERE w >= 0) AS w, (SELECT COUNT(*) FROM {table}) AS n",
            abort).ConfigureAwait(false);
        if (answer is null)
            return code != NoAnswer;

        readsByGroup.AddOrUpdate(choice.Group, 1, (_, n) => n + 1);
        long amount = answer.Rows[0][0].GetInt64(), write = answer.Rows[0][1].GetInt64(), rows = answer.Rows[0][2].GetInt64();
        if (amount != rows || write != rows)
            Report(lane, "index-mismatch", $"one statement counts {rows} rows, {amount} entries of {EditionShape.AmountIndex} and {write} of {choice.Shape.WriteIndex} through {Via(choice, node)}");
        CheckCount(lane, rows, inv, ok, $"COUNT(*) beside the indexes through {Via(choice, node)}");
        return true;
    }

    private async Task<bool> ViewRowAsync(Lane lane, NodePlan node, Random rng, CancellationToken abort)
    {
        long key = PickRow(rng);
        Choice choice = Pick(lane, rng, writes: false);
        EditionRequest request = new(choice.Edition, EditionShape.View, []);
        (SqlAnswer? answer, string code, double inv, double ok) = await AskAsync(
            lane, "view read", node, choice, request, $"SELECT id, w, amt FROM {EditionShape.View} WHERE id = {key}", abort).ConfigureAwait(false);
        if (answer is null)
            return code != NoAnswer;

        readsByGroup.AddOrUpdate(choice.Group, 1, (_, n) => n + 1);
        string via = $"the view through {Via(choice, node)}";
        if (answer.Rows.Count != 1)
            Report(lane, answer.Rows.Count == 0 ? "missing-row" : "duplicate-row", $"{via} returned {answer.Rows.Count} rows for row {key}");
        else if (CheckRows(lane, request, answer, whole: false, via, inv, ok) is { } rows)
            lane.Ledger.Read(rows[0].Key, rows[0].W, inv, ok, via);
        return true;
    }

    private async Task<bool> ReadManyAsync(Lane lane, NodePlan node, Random rng, string operation, CancellationToken abort)
    {
        Choice choice = Pick(lane, rng, writes: false);
        string table = choice.Shape.Table;
        (EditionRequest request, string sql) = operation switch
        {
            "index scan" => (new EditionRequest(choice.Edition, table, ["w", "amt", EditionShape.AmountIndex]),
                $"SELECT id, w, amt FROM {table}@{{FORCE_INDEX={EditionShape.AmountIndex}}} WHERE amt >= 0"),
            "view scan" => (new EditionRequest(choice.Edition, EditionShape.View, []), $"SELECT id, w, amt FROM {EditionShape.View}"),
            _ => (new EditionRequest(choice.Edition, table, []), $"SELECT * FROM {table}"),
        };
        (SqlAnswer? answer, string code, double inv, double ok) = await AskAsync(lane, operation, node, choice, request, sql, abort).ConfigureAwait(false);
        if (answer is null)
            return code != NoAnswer;

        readsByGroup.AddOrUpdate(choice.Group, 1, (_, n) => n + 1);
        string via = $"a {operation} through {Via(choice, node)}";
        if (CheckRows(lane, request, answer, whole: operation == "table scan", via, inv, ok) is { } rows)
            lane.Ledger.ReadAll(rows, inv, ok, via);
        return true;
    }
}
