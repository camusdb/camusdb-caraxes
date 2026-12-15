/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using Caraxes.Core.Cluster;
using Caraxes.Core.Ddl;
using Caraxes.Core.Nemesis;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Editions;

/// <summary>The operator of a lane: the edition block, the deadline, the completion and the rollback.</summary>
public sealed partial class EditionsDriver
{
    private readonly List<EditionMigrationRecord> migrations = [];

    private async Task OperatorAsync(Lane lane, CancellationToken stop, CancellationToken abort)
    {
        Random rng = NewRandom();
        double lastSuccess = Now();
        bool reported = false;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                lane.Phase = "stable";
                await DelayAsync(rng.Next(spec.StableMs + 1), stop).ConfigureAwait(false);
                if (stop.IsCancellationRequested)
                    break;

                string ending = Draw(spec.Endings, rng);
                EditionPlan plan = EditionPlan.Draw(++lane.Gen, lane.Current.Edition, lane.Current.Shape, spec.Changes, rng);
                EditionMigrationRecord record = await RunBlockAsync(lane, plan, ending == "block_rollback", rng, abort).ConfigureAwait(false);
                if (record.Block is "committed" or "rolled-back")
                {
                    lastSuccess = Now();
                    reported = false;
                }
                else if (!reported && Now() - lastSuccess > spec.StuckSeconds * 1000)
                {
                    reported = true;
                    Report(lane, "stuck", $"no edition block ended as its operator asked for {(Now() - lastSuccess) / 1000:0} s; the last one: {record.Code} {record.Detail}");
                }

                if (lane.Current.Kind == EditionPhaseKind.Stable)
                {
                    if (record.Block != "rolled-back")
                        await Task.Delay(500, abort).ConfigureAwait(false);
                    continue;
                }

                // An adopted migration is an earlier one than the block that met it.
                EditionMigrationRecord live = lane.LiveRecord ?? record;
                lane.Phase = "active";
                if (Gate.Meet("active", lane.Name, PickNode(rng), "both editions are live") is { } meeting)
                {
                    meeting.StatementInv = Now();
                    await DelayAsync(Math.Max(spec.ActiveMinMs, 2500), CancellationToken.None).ConfigureAwait(false);
                    meeting.StatementEnd = Now();
                }

                await Task.Delay(rng.Next(spec.ActiveMinMs, spec.ActiveMaxMs + 1), abort).ConfigureAwait(false);
                await EndMigrationAsync(lane, live, ending, rng, stop, abort).ConfigureAwait(false);
                lastSuccess = Now();
            }
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
        }
        finally
        {
            lane.Phase = "stable";
        }
    }

    private static string Draw(Dictionary<string, int> weights, Random rng)
    {
        int roll = rng.Next(weights.Values.Sum());
        foreach ((string name, int weight) in weights)
        {
            if (roll < weight)
                return name;
            roll -= weight;
        }

        return weights.Keys.First();
    }

    private void Record(EditionMigrationRecord record)
    {
        lock (migrations)
            if (!migrations.Contains(record))
                migrations.Add(record);
    }

    private void LogState(Lane lane, string what)
        => history.Add(new { t = "state", at = Math.Round(Now(), 1), lane = lane.Name, what, states = string.Join(" | ", lane.Timeline.OpenSpans().Select(s => s.ToString())) });

    private static EditionSpan ActiveSpan(EditionPlan plan, double from) => new()
    {
        Kind = EditionPhaseKind.Active, Edition = plan.Previous, Shape = plan.From, NewEdition = plan.Name, NewShape = plan.To, From = from,
    };

    /// <summary>Runs one edition block in an explicit transaction on a random node, up to the answer of its COMMIT. After
    /// it, <see cref="Lane.Current"/> is the migration when the block committed, or when it met an earlier one whose
    /// COMMIT had no answer.</summary>
    private async Task<EditionMigrationRecord> RunBlockAsync(Lane lane, EditionPlan plan, bool rollBack, Random rng, CancellationToken abort)
    {
        NodePlan node = PickNode(rng);
        EditionMigrationRecord record = new()
        {
            Lane = lane.Name, Name = plan.Name, Previous = plan.Previous, Changes = plan.Statements.Select(s => s.Kind).ToList(), Node = node.Name, Begin = Now(),
        };
        Record(record);
        lane.Phase = "block";

        EditionMigrationRecord Refused(string code, string detail)
        {
            record.Block = "refused";
            record.Code = code;
            record.Detail = detail;
            if (code == "CADB0857")
                Report(lane, "expression-failure", $"the block of {plan.Name}: {detail}");
            else if (!ExpectedDdlCodes.Contains(code))
                Report(lane, $"code-{code}", $"the block of {plan.Name} on {node.Name}: {detail}", graded: false);
            history.Add(new { t = "block", at = Math.Round(Now(), 1), lane = lane.Name, name = plan.Name, node = node.Name, outcome = "refused", code, detail });
            return record;
        }

        if (await BeginAsync(node, lane.Database, abort).ConfigureAwait(false) is not DdlTxnHandle txn)
            return Refused(NoAnswer, $"{node.Name} did not begin a transaction");

        lane.Upcoming = (plan.Name, plan.To);
        try
        {
            string begin = $"BEGIN EDITION '{plan.Name}' WITH (DEADLINE = '2 days')";
            (SqlAnswer? began, string beginCode, string beginMessage) = await SendAsync(txn, begin, ddlTimeout, abort).ConfigureAwait(false);
            if (began is null)
            {
                await RollbackQuietlyAsync(txn).ConfigureAwait(false);
                if (beginCode == "CADB0855" && lane.Doubt is not null)
                    await AdoptAsync(lane, $"BEGIN EDITION '{plan.Name}' answered {beginCode}", abort).ConfigureAwait(false);
                else if (beginCode == "CADB0855")
                    Report(lane, "end-state", $"BEGIN EDITION '{plan.Name}' met a live migration that nothing left: {beginMessage}");
                return Refused(beginCode, $"BEGIN EDITION: {beginMessage}");
            }

            if (lane.Doubt is { } doubt)
            {
                // The block holds the schema lock and found no live migration, so the earlier block did not commit.
                lane.Timeline.Close(doubt.Span, Now());
                doubt.Record.Block = doubt.Definite ? "refused" : "unknown, did not commit";
                lane.Doubt = null;
                LogState(lane, $"{doubt.Plan.Name} did not commit");
            }

            foreach (EditionStatement statement in plan.Statements)
            {
                lane.Phase = statement.Fills ? "fill" : "block";
                EditionMeeting? meeting = statement.Fills ? Gate.Meet("fill", lane.Name, node, statement.Sql) : null;
                double inv = Now();
                (SqlAnswer? answer, string code, string message) = await SendAsync(txn, statement.Sql, ddlTimeout, abort).ConfigureAwait(false);
                double end = Now();
                if (meeting is not null)
                    (meeting.StatementInv, meeting.StatementEnd) = (inv, end);
                if (answer is null)
                {
                    await RollbackQuietlyAsync(txn).ConfigureAwait(false);
                    return Refused(code, $"{statement.Kind}: {message}");
                }

                record.StatementMs[statement.Kind] = Math.Round(end - inv, 1);
            }

            if (rollBack)
            {
                await RollbackQuietlyAsync(txn).ConfigureAwait(false);
                record.Block = "rolled-back";
                history.Add(new { t = "block", at = Math.Round(Now(), 1), lane = lane.Name, name = plan.Name, node = node.Name, outcome = "rolled-back" });
                return record;
            }

            return await CommitBlockAsync(lane, plan, record, node, txn, rng, Refused, abort).ConfigureAwait(false);
        }
        finally
        {
            lane.Upcoming = null;
        }
    }

    private async Task<EditionMigrationRecord> CommitBlockAsync(
        Lane lane, EditionPlan plan, EditionMigrationRecord record, NodePlan node, DdlTxnHandle txn, Random rng,
        Func<string, string, EditionMigrationRecord> refused, CancellationToken abort)
    {
        lane.Phase = "commit";
        EditionMeeting? meeting = Gate.Meet("commit", lane.Name, node, $"COMMIT of the block of {plan.Name}");
        if (meeting is not null)
            await Task.Delay(rng.Next(0, 200), abort).ConfigureAwait(false);

        record.CommitInv = Now();
        EditionSpan active = lane.Timeline.Open(ActiveSpan(plan, record.CommitInv.Value));
        LogState(lane, $"COMMIT of {plan.Name} sent to {node.Name}");
        string code = "", message = "";
        for (int attempt = 1; attempt <= 12; attempt++)
        {
            try
            {
                SqlAnswer commit = await client.CommitAsync(txn, ddlTimeout, abort).ConfigureAwait(false);
                (code, message) = commit.Ok ? ("", "") : (commit.Code, commit.Message);
            }
            catch (DdlNoAnswerException e)
            {
                (code, message) = (NoAnswer, e.Message);
            }

            if (meeting is not null && meeting.StatementEnd is null)
                (meeting.StatementInv, meeting.StatementEnd) = (record.CommitInv, Now());
            if (code != "CADB0509")
                break;
            record.Detail = $"COMMIT answered CADB0509 {attempt} time(s)";
            await Task.Delay(SqlFault.Backoff(attempt), abort).ConfigureAwait(false);
        }

        if (code.Length == 0)
        {
            record.CommitOk = Now();
            record.Block = "committed";
            lane.Timeline.CloseOthers(active, record.CommitOk.Value);
            lane.Current = active;
            lane.LiveRecord = record;
            LogState(lane, $"COMMIT of {plan.Name} answered");
            return record;
        }

        // CADB0509 first, then another refusal: the first commit attempt can have committed.
        bool definite = DefiniteCommitRefusals.Contains(code) && record.Detail.Length == 0;
        if (definite)
            lane.Timeline.Close(active, Now());
        lane.Doubt = (plan, active, definite, record);
        refused(code, $"COMMIT: {message}");
        record.Block = definite ? "refused" : "unknown";
        LogState(lane, $"COMMIT of {plan.Name}: {code}");

        if (!definite)
        {
            for (int look = 0; look < 10 && lane.Doubt is not null; look++)
            {
                if ((await StatesAsync(lane, abort).ConfigureAwait(false)).Values.Any(s => s?.GetValueOrDefault(plan.Name) == "Active"))
                    await AdoptAsync(lane, "a node shows it Active", abort).ConfigureAwait(false);
                else
                    await Task.Delay(1000, abort).ConfigureAwait(false);
            }
        }

        return record;
    }

    /// <summary>Takes a migration whose COMMIT had no answer, or was refused, as live, because the cluster shows it.</summary>
    private async Task AdoptAsync(Lane lane, string why, CancellationToken abort)
    {
        if (lane.Doubt is not { } doubt)
            return;

        // A definite refusal closed the span, so the state opens again from now.
        EditionSpan active = doubt.Definite ? lane.Timeline.Open(ActiveSpan(doubt.Plan, Now())) : doubt.Span;
        if (doubt.Definite)
            Report(lane, "refused-but-committed", $"the COMMIT of {doubt.Plan.Name} answered {doubt.Record.Code}, and the edition is live: {why}");
        lane.Doubt = null;
        lane.Current = active;
        lane.LiveRecord = doubt.Record;
        doubt.Record.Block = "committed";
        doubt.Record.Detail = $"no answer, then: {why}";
        LogState(lane, $"{doubt.Plan.Name} is live: {why}");

        // No COMMIT answered, so nothing promised the change on every node. The old state stays possible until each shows it.
        for (int look = 0; look < 15; look++)
        {
            Dictionary<string, Dictionary<string, string>?> states = await StatesAsync(lane, abort).ConfigureAwait(false);
            if (states.Values.All(s => s?.GetValueOrDefault(doubt.Plan.Name) == "Active"))
            {
                lane.Timeline.CloseOthers(active, Now());
                LogState(lane, $"every node shows {doubt.Plan.Name}");
                return;
            }

            await Task.Delay(1000, abort).ConfigureAwait(false);
        }
    }

    /// <summary>The state of each edition on each node, by name; null for a node that did not answer.</summary>
    private async Task<Dictionary<string, Dictionary<string, string>?>> StatesAsync(Lane lane, CancellationToken abort)
    {
        Dictionary<string, Dictionary<string, string>?> states = [];
        foreach (NodePlan node in nodes)
        {
            (SqlAnswer? answer, _, _) = await SendAsync(node, lane.Database, "SHOW EDITIONS", TimeSpan.FromSeconds(5), abort).ConfigureAwait(false);
            if (answer is null)
            {
                states[node.Name] = null;
                continue;
            }

            int name = IndexOf(answer, "name"), state = IndexOf(answer, "state"), error = IndexOf(answer, "last_error");
            states[node.Name] = answer.Rows.ToDictionary(r => SqlRest.Canonical(r[name]), r => SqlRest.Canonical(r[state]), StringComparer.Ordinal);
            foreach (System.Text.Json.JsonElement[] row in answer.Rows.Where(r => SqlRest.Canonical(r[error]) != "NULL"))
                states[node.Name]!["last_error"] = $"{SqlRest.Canonical(row[name])}: {SqlRest.Canonical(row[error])}";
        }

        return states;
    }

    /// <summary>Sends the completion or the rollback until it answers. After the run (<paramref name="stop"/>), an ending that
    /// is past the stuck limit is left for <see cref="VerifyEndStateAsync"/>.</summary>
    private async Task EndMigrationAsync(Lane lane, EditionMigrationRecord record, string ending, Random rng, CancellationToken stop, CancellationToken abort)
    {
        if (ending is "deadline" or "block_rollback")
        {
            if (ending == "deadline")
            {
                record.Deadline = true;
                await DeadlineAsync(lane, rng, abort).ConfigureAwait(false);
            }

            ending = rng.Next(5) < 3 ? "complete" : "rollback";
        }

        bool rollBack = ending == "rollback", force = ending == "complete";
        if (ending == "complete_clean")
        {
            lane.OnlyNew = true;
            lane.Phase = "active, new clients only";
            await Task.Delay(spec.QuietMs, abort).ConfigureAwait(false);
        }

        string phase = rollBack ? "rollback" : "complete";
        EditionSpan live = lane.Current;
        record.Ending = ending;
        lane.Phase = phase;
        EditionSpan? target = null;
        bool reported = false;
        for (int attempt = 1; ; attempt++)
        {
            NodePlan node = PickNode(rng);
            string sql = rollBack
                ? $"ALTER DATABASE {lane.Database} ROLLBACK EDITION '{live.NewEdition}'"
                : $"ALTER DATABASE {lane.Database} COMPLETE EDITION '{live.NewEdition}'{(force ? " FORCE" : "")}";
            EditionMeeting? meeting = attempt == 1 ? Gate.Meet(phase, lane.Name, node, sql) : null;
            if (meeting is not null)
                await Task.Delay(rng.Next(0, 150), abort).ConfigureAwait(false);

            double inv = Now();
            record.EndInv ??= inv;
            target ??= lane.Timeline.Open(new EditionSpan
            {
                Kind = EditionPhaseKind.Stable, Edition = rollBack ? live.Edition : live.NewEdition!, Shape = rollBack ? live.Shape : live.NewShape!, From = inv,
            });
            LogState(lane, $"{phase} of {live.NewEdition} sent to {node.Name}");
            (SqlAnswer? answer, string code, string message) = await SendAsync(node, lane.Database, sql, ddlTimeout, abort).ConfigureAwait(false);
            double end = Now();
            if (meeting is not null)
                (meeting.StatementInv, meeting.StatementEnd) = (inv, end);
            record.EndAttempts = attempt;

            if (answer is not null)
            {
                record.EndOk = end;
                lane.Timeline.CloseOthers(target, end);
                lane.Current = target;
                lane.Retired = rollBack ? (live.NewEdition!, live.NewShape!) : (live.Edition, live.Shape);
                lane.LiveRecord = null;
                lane.OnlyNew = false;
                LogState(lane, $"{phase} of {live.NewEdition} answered");
                return;
            }

            record.EndCodes.Add(code);
            history.Add(new { t = "ending", at = Math.Round(end, 1), lane = lane.Name, name = live.NewEdition, node = node.Name, attempt, code, message });

            if (code == "CADB0859" && !force)
            {
                // Refused before the first step, or taken back to Active: the previous edition is in service again.
                lane.Timeline.Close(target, end);
                target = null;
                force = attempt >= 4;
            }
            else if (!ExpectedDdlCodes.Contains(code))
            {
                Report(lane, $"code-{code}", $"attempt {attempt} of: {sql} on {node.Name}: {message}", graded: false);
            }

            if (!reported && end - record.EndInv > spec.StuckSeconds * 1000)
            {
                reported = true;
                Dictionary<string, Dictionary<string, string>?> states = await StatesAsync(lane, abort).ConfigureAwait(false);
                Report(lane, "stuck", $"the {phase} of {live.NewEdition} did not end in {(end - record.EndInv.Value) / 1000:0} s and {attempt} statements; the last answer: {code} {message}; " +
                                      $"states: {string.Join("; ", states.Select(s => $"{s.Key} {(s.Value is null ? "no answer" : string.Join(", ", s.Value.Where(e => e.Key == live.NewEdition || e.Key == "last_error").Select(e => $"{e.Key} {e.Value}")))}"))}");
            }

            if (reported && stop.IsCancellationRequested)
                return;
            await Task.Delay(Math.Min(250 * attempt, 2000), abort).ConfigureAwait(false);
        }
    }

    /// <summary>Gives the live migration a short deadline, requires every node to refuse the previous edition after it, and
    /// half of the time opens the previous edition again.</summary>
    private async Task DeadlineAsync(Lane lane, Random rng, CancellationToken abort)
    {
        lane.Phase = "deadline";
        EditionSpan live = lane.Current;
        double first = Now();
        if (await AlterDeadlineAsync(lane, live, $"{spec.DeadlineSeconds} seconds", rng, abort).ConfigureAwait(false) is not double sent)
            return;

        EditionSpan closed = lane.Timeline.Open(new EditionSpan
        {
            Kind = EditionPhaseKind.Closed, Edition = live.Edition, Shape = live.Shape, NewEdition = live.NewEdition, NewShape = live.NewShape,
            From = first + spec.DeadlineSeconds * 1000,
        });
        LogState(lane, $"deadline of {live.NewEdition} in {spec.DeadlineSeconds} s");
        double due = sent + spec.DeadlineSeconds * 1000, limit = due + spec.DeadlineGraceSeconds * 1000;
        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, due - Now())), abort).ConfigureAwait(false);

        List<NodePlan> open = nodes.ToList();
        Dictionary<string, string> last = [];
        while (open.Count > 0 && Now() < limit)
        {
            foreach (NodePlan node in open.ToList())
            {
                (_, string code, _) = await SendAsync(node, lane.Named(live.Edition), $"SELECT id FROM {live.Shape.Table} WHERE id = 1", TimeSpan.FromSeconds(5), abort).ConfigureAwait(false);
                last[node.Name] = code.Length == 0 ? "ok" : code;
                if (code == EditionTimeline.DeadlinePassed)
                    open.Remove(node);
            }

            if (open.Count > 0)
                await Task.Delay(100, abort).ConfigureAwait(false);
        }

        if (open.Count == 0)
        {
            lock (findingsGate)
                result.DeadlineLatenessMaxSeconds = Math.Max(result.DeadlineLatenessMaxSeconds ?? 0, Math.Round((Now() - due) / 1000, 2));
            lane.Timeline.CloseOthers(closed, Now());
            lane.Current = closed;
            LogState(lane, $"every node refuses {live.Edition}");
        }
        else
        {
            Report(lane, "deadline-late", $"{spec.DeadlineGraceSeconds} s after the deadline of {live.NewEdition}, not every node refuses {live.Edition}: " +
                                          string.Join(", ", open.Select(n => $"{n.Name} {last.GetValueOrDefault(n.Name)}")), graded: false);
        }

        await Task.Delay(rng.Next(500, 2000), abort).ConfigureAwait(false);
        if (rng.Next(2) == 0)
            return;

        EditionSpan reopened = lane.Timeline.Open(new EditionSpan
        {
            Kind = EditionPhaseKind.Active, Edition = live.Edition, Shape = live.Shape, NewEdition = live.NewEdition, NewShape = live.NewShape, From = Now(),
        });
        if (await AlterDeadlineAsync(lane, live, "none", rng, abort).ConfigureAwait(false) is null)
            return;
        lane.Timeline.CloseOthers(reopened, Now());
        lane.Current = reopened;
        LogState(lane, $"{live.Edition} takes requests again");
        await Task.Delay(1000, abort).ConfigureAwait(false);
    }

    /// <summary>Sends the statement until a node accepts it. Returns when the accepted one was sent, or null after the
    /// stuck limit.</summary>
    private async Task<double?> AlterDeadlineAsync(Lane lane, EditionSpan live, string deadline, Random rng, CancellationToken abort)
    {
        double start = Now();
        string last = "";
        for (int attempt = 1; Now() - start < spec.StuckSeconds * 1000; attempt++)
        {
            NodePlan node = PickNode(rng);
            double inv = Now();
            (SqlAnswer? answer, string code, string message) = await SendAsync(node, lane.Database,
                $"ALTER DATABASE {lane.Database} ALTER EDITION '{live.NewEdition}' SET (DEADLINE = '{deadline}')", statementTimeout, abort).ConfigureAwait(false);
            if (answer is not null)
                return inv;
            last = $"{code} {message}";
            if (!ExpectedDdlCodes.Contains(code))
                Report(lane, $"code-{code}", $"ALTER EDITION '{live.NewEdition}' on {node.Name}: {message}", graded: false);
            await Task.Delay(Math.Min(250 * attempt, 2000), abort).ConfigureAwait(false);
        }

        Report(lane, "stuck", $"ALTER EDITION '{live.NewEdition}' SET (DEADLINE = '{deadline}') did not succeed in {spec.StuckSeconds} s: {last}");
        return null;
    }
}
