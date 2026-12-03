/**
 * This file is part of Caraxes
 *
 * For the full copyright and license information, please view the LICENSE
 * file that was distributed with this source code.
 */

using System.Net;
using System.Text;
using System.Text.Json;
using Caraxes.Core.Cluster;
using Caraxes.Core.Schema;

namespace Caraxes.Core.Ddl;

/// <summary>An explicit transaction on one node: the node and the handle its statements carry.</summary>
public sealed record DdlTxnHandle(NodePlan Node, string Database, long Physical, uint Counter)
{
    /// <summary>The handle as <c>SHOW TRANSACTIONS</c> ends its <c>transaction_id</c>: <c>{pt}.{counter}</c>.</summary>
    public string Id => $"{Physical}.{Counter}";
}

/// <summary>No node answered: the node died, the request outlived its bound, or the answer was not an envelope.</summary>
public sealed class DdlNoAnswerException : Exception
{
    public DdlNoAnswerException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// The SQL client of the DDL driver: the REST routes of <see cref="SqlRest"/> and <see cref="SqlSession"/>, over one
/// pooled <see cref="HttpClient"/>. The driver sends hundreds of statements a second; a client per request, as the
/// faults use, would leave a socket in TIME_WAIT for each. A refusal comes back as a non-ok answer; no answer throws
/// <see cref="DdlNoAnswerException"/>, and the run's own cancellation throws <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class DdlClient : IDisposable
{
    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 256,
        AutomaticDecompression = DecompressionMethods.None,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public Task<SqlAnswer> ExecuteAsync(NodePlan node, string database, string sql, TimeSpan timeout, CancellationToken cancellationToken) =>
        SendAsync(node, SqlRest.RouteFor(sql), new { databaseName = database, sql }, timeout, cancellationToken);

    public Task<SqlAnswer> ExecuteAsync(DdlTxnHandle txn, string sql, TimeSpan timeout, CancellationToken cancellationToken) =>
        SendAsync(txn.Node, SqlRest.RouteFor(sql),
            new { databaseName = txn.Database, sql, txnIdPT = txn.Physical, txnIdCounter = txn.Counter }, timeout, cancellationToken);

    /// <summary>Begins a transaction. A refusal throws <see cref="DdlNoAnswerException"/> too: nothing began.</summary>
    public async Task<DdlTxnHandle> BeginAsync(NodePlan node, string database, TimeSpan timeout, CancellationToken cancellationToken)
    {
        string body = await PostAsync(node, "/start-transaction", new { databaseName = database }, timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("status", out JsonElement status) && status.GetString() == "ok")
                return new DdlTxnHandle(node, database, root.GetProperty("txnIdPT").GetInt64(), root.GetProperty("txnIdCounter").GetUInt32());
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new DdlNoAnswerException($"{node.Name} answered BEGIN with no envelope: {Abbreviate(body)}", e);
        }

        throw new DdlNoAnswerException($"{node.Name} did not begin a transaction: {Abbreviate(body)}");
    }

    public Task<SqlAnswer> CommitAsync(DdlTxnHandle txn, TimeSpan timeout, CancellationToken cancellationToken) =>
        SendAsync(txn.Node, "/commit-transaction", new { databaseName = txn.Database, txnIdPT = txn.Physical, txnIdCounter = txn.Counter },
            timeout, cancellationToken);

    public Task<SqlAnswer> RollbackAsync(DdlTxnHandle txn, TimeSpan timeout, CancellationToken cancellationToken) =>
        SendAsync(txn.Node, "/rollback-transaction", new { databaseName = txn.Database, txnIdPT = txn.Physical, txnIdCounter = txn.Counter },
            timeout, cancellationToken);

    private async Task<SqlAnswer> SendAsync(NodePlan node, string route, object body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        string answer = await PostAsync(node, route, body, timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            return SqlRest.Parse(answer);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            throw new DdlNoAnswerException($"{node.Name} answered with no envelope: {Abbreviate(answer)}", e);
        }
    }

    private async Task<string> PostAsync(NodePlan node, string route, object body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(timeout);

        try
        {
            using StringContent content = new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await http
                .PostAsync($"http://localhost:{node.HostRestPort}{route}", content, bound.Token).ConfigureAwait(false);
            return await response.Content.ReadAsStringAsync(bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException e)
        {
            throw new DdlNoAnswerException($"{node.Name} did not answer within {timeout.TotalSeconds:0} s", e);
        }
        catch (HttpRequestException e)
        {
            throw new DdlNoAnswerException($"{node.Name}: {e.Message}", e);
        }
    }

    public static string Abbreviate(string text)
    {
        string flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= 200 ? flat : flat[..200] + "…";
    }

    public void Dispose() => http.Dispose();
}
