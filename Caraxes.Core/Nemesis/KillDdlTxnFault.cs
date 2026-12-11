/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Diagnostics;
using System.Text.Json;
using Caraxes.Core.Cluster;
using Caraxes.Core.Ddl;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Nemesis;

/// <summary>
/// Kills the transaction that holds the DDL lock of the workload's database: <c>SHOW CLUSTER TRANSACTIONS</c> on the
/// target node until a row shows <c>holds_ddl_lock</c> (preferring a transaction held by another node, so the kill
/// crosses nodes), then <c>KILL TRANSACTION</c> from the target. The spec says every way a transaction ends frees the
/// lock, so the next DDL must go through; the killed transaction must never commit. A holder that ended between the
/// SHOW and the KILL (<see cref="HolderEnded"/>) is a miss: the fault looks again and kills the next holder, until
/// <c>kill_wait_seconds</c> runs out. The outcome goes to the DDL history, where <see cref="DdlChecker"/> matches it to
/// its migration.
/// </summary>
public sealed class KillDdlTxnFault : IFault
{
    /// <summary>The KILL answers that say the holder ended before the kill reached it: it committed, or a finalize
    /// already owned it (<c>CADB0501</c>), or no open transaction has its id (<c>CADB0566</c>).</summary>
    public static readonly IReadOnlySet<string> HolderEnded = new HashSet<string>(StringComparer.Ordinal) { "CADB0501", "CADB0566" };

    /// <summary>The KILL fenced the transaction, so it runs no further statement and cannot commit, but its rollback had
    /// not ended when the kill stopped waiting (a statement of it still ran). A kill, like an ok answer.</summary>
    public const string KillPending = "CADB0568";

    private readonly NemesisContext context;

    private readonly TimeSpan wait;

    private readonly Func<NodePlan, string, TimeSpan, CancellationToken, Task<SqlAnswer>> execute;

    private string? lastOutcome;

    public KillDdlTxnFault(NemesisContext context, TimeSpan wait, Func<NodePlan, string, TimeSpan, CancellationToken, Task<SqlAnswer>>? execute = null)
    {
        this.context = context;
        this.wait = wait;
        this.execute = execute ?? ((node, sql, timeout, ct) => SqlRest.ExecuteAsync(node, context.Database, sql, timeout, ct));
    }

    public string Kind => "kill-ddl-txn";

    public bool Healable => true;

    public string Describe(NodePlan target) => lastOutcome ?? $"kill the DDL lock holder from {target.Name}";

    private double Now(Stopwatch fallback) => context.DdlNow?.Invoke() ?? fallback.Elapsed.TotalMilliseconds;

    public async Task InjectAsync(NodePlan target, ClusterPlan plan, CancellationToken cancellationToken)
    {
        Stopwatch timer = Stopwatch.StartNew();
        DdlKillRecord record = new() { FromNode = target.Name, Inv = Now(timer) };
        TimeSpan timeout = TimeSpan.FromSeconds(30);

        HashSet<string> tried = new(StringComparer.Ordinal);

        try
        {
            while (true)
            {
                SqlAnswer show = await execute(target, "SHOW CLUSTER TRANSACTIONS", timeout, cancellationToken).ConfigureAwait(false);
                if (show.Ok && PickHolder(show, context.Database, target.Ip, tried) is (string id, string address))
                {
                    tried.Add(id);
                    double inv = Now(timer);
                    SqlAnswer kill = await execute(target, $"KILL TRANSACTION '{id}'", timeout, cancellationToken).ConfigureAwait(false);
                    double ok = Now(timer);

                    if (!kill.Ok && HolderEnded.Contains(kill.Code) && timer.Elapsed <= wait)
                    {
                        // The holder ended first; the lock has likely passed to the next migration already.
                        record.Missed.Add(new DdlKillMiss { TxnId = id, HolderAddress = address, Inv = inv, Ok = ok, Code = kill.Code, Detail = kill.Message });
                        continue;
                    }

                    record.Found = true;
                    record.TxnId = id;
                    record.HolderAddress = address;
                    record.Inv = inv;
                    record.Ok = ok;
                    record.Killed = kill.Ok || kill.Code == KillPending;
                    record.Code = kill.Ok ? "" : kill.Code;
                    record.Detail = kill.Ok ? "" : kill.Message;
                    break;
                }

                if (timer.Elapsed > wait)
                {
                    record.Detail = !show.Ok
                        ? show.Describe()
                        : record.Missed.Count > 0
                            ? $"every holder of the DDL lock of '{context.Database}' in {wait.TotalSeconds:0} s ended before its KILL"
                            : $"no transaction held the DDL lock of '{context.Database}' for {wait.TotalSeconds:0} s";
                    break;
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            record.Detail = $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            context.RecordDdlKill(record);
            string missed = record.Missed.Count == 0
                ? ""
                : $"; {record.Missed.Count} earlier holder(s) ended before their KILL: {string.Join(", ", record.Missed.Select(m => $"{m.TxnId} {m.Code}"))}";
            lastOutcome = (record.Killed
                ? $"killed {record.TxnId} (held on {record.HolderAddress}) from {target.Name}{(record.Code.Length > 0 ? $", rollback still pending ({record.Code})" : "")}"
                : record.Found
                    ? $"KILL {record.TxnId} from {target.Name} refused: {record.Code} {record.Detail}"
                    : $"no DDL lock holder killed from {target.Name}: {record.Detail}") + missed;
        }
    }

    /// <summary>The <c>transaction_id</c> and node address of a transaction that holds the DDL lock of
    /// <paramref name="database"/>, preferring one held on a node other than <paramref name="fromIp"/>, and never one
    /// in <paramref name="skip"/> (holders a KILL already missed).</summary>
    public static (string Id, string Address)? PickHolder(SqlAnswer show, string database, string fromIp, IReadOnlySet<string>? skip = null)
    {
        int Column(string name)
        {
            for (int i = 0; i < show.Columns.Count; i++)
                if (string.Equals(show.Columns[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        int id = Column("transaction_id"), node = Column("node"), db = Column("database_name"), holds = Column("holds_ddl_lock");
        if (id < 0 || holds < 0)
            return null;

        List<(string Id, string Address)> holders = show.Rows
            .Where(r => r[holds].ValueKind == JsonValueKind.True && (db < 0 || SqlRest.Canonical(r[db]) == database))
            .Select(r => (SqlRest.Canonical(r[id]), node >= 0 ? SqlRest.Canonical(r[node]) : ""))
            .Where(h => skip is null || !skip.Contains(h.Item1))
            .ToList();
        if (holders.Count == 0)
            return null;

        return holders.FirstOrDefault(h => !h.Address.StartsWith(fromIp + ":", StringComparison.Ordinal)) is { Id: not null } other
            ? other
            : holders[0];
    }

    /// <summary>Nothing to undo; the heal only closes the window.</summary>
    public Task HealAsync(NodePlan target, ClusterPlan plan, CancellationToken cancellationToken) => Task.CompletedTask;
}
