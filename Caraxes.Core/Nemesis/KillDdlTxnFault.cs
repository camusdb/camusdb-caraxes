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
/// lock, so the next DDL must go through; the killed transaction must never commit. The outcome goes to the DDL history,
/// where <see cref="DdlChecker"/> matches it to its migration.
/// </summary>
public sealed class KillDdlTxnFault : IFault
{
    private readonly NemesisContext context;

    private readonly TimeSpan wait;

    private string? lastOutcome;

    public KillDdlTxnFault(NemesisContext context, TimeSpan wait)
    {
        this.context = context;
        this.wait = wait;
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

        try
        {
            while (true)
            {
                SqlAnswer show = await SqlRest.ExecuteAsync(target, context.Database, "SHOW CLUSTER TRANSACTIONS", timeout, cancellationToken).ConfigureAwait(false);
                if (show.Ok && PickHolder(show, context.Database, target.Ip) is (string id, string address))
                {
                    record.Found = true;
                    record.TxnId = id;
                    record.HolderAddress = address;
                    record.Inv = Now(timer);
                    SqlAnswer kill = await SqlRest.ExecuteAsync(target, context.Database, $"KILL TRANSACTION '{id}'", timeout, cancellationToken).ConfigureAwait(false);
                    record.Ok = Now(timer);
                    record.Killed = kill.Ok;
                    record.Code = kill.Ok ? "" : kill.Code;
                    record.Detail = kill.Ok ? "" : kill.Message;
                    break;
                }

                if (timer.Elapsed > wait)
                {
                    record.Detail = show.Ok ? $"no transaction held the DDL lock of '{context.Database}' for {wait.TotalSeconds:0} s" : show.Describe();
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
            lastOutcome = record.Killed
                ? $"killed {record.TxnId} (held on {record.HolderAddress}) from {target.Name}"
                : record.Found
                    ? $"KILL {record.TxnId} from {target.Name} refused: {record.Code} {record.Detail}"
                    : $"no DDL lock holder found from {target.Name}: {record.Detail}";
        }
    }

    /// <summary>The <c>transaction_id</c> and node address of a transaction that holds the DDL lock of
    /// <paramref name="database"/>, preferring one held on a node other than <paramref name="fromIp"/>.</summary>
    public static (string Id, string Address)? PickHolder(SqlAnswer show, string database, string fromIp)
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
