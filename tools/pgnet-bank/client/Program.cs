// Bank benchmark against PostgreSQL through Npgsql, shaped like the CamusDB bank workload: a closed
// loop of N workers with one connection each, every worker picking a point read (any row) or a
// transfer (two rows, one transaction: SELECT, UPDATE, SELECT, UPDATE, COMMIT) with a bounded retry
// on conflicts. Npgsql sends BEGIN with the first statement, so a transfer is five round trips.
// The summary holds the generator's own CPU over the window and, when --server-cpu-stat names the
// server container's cgroup cpu.stat, the server's CPU over the same window.
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;

Dictionary<string, string> opt = new();
for (int i = 0; i + 1 < args.Length; i += 2)
    opt[args[i].TrimStart('-')] = args[i + 1];

string Get(string key, string fallback) => opt.TryGetValue(key, out string? v) ? v : fallback;

string[] hosts = Get("hosts", "pgbank-server").Split(',');
string database = Get("database", "bank");
string port = Get("port", "5432");
string user = Get("user", "postgres");
string serverCpuStat = Get("server-cpu-stat", "");
int rows = int.Parse(Get("rows", "2000"));
int workers = int.Parse(Get("workers", "256"));
int readPercent = int.Parse(Get("read-percent", "50"));
double warmupSeconds = double.Parse(Get("warmup", "360"), CultureInfo.InvariantCulture);
double measureSeconds = double.Parse(Get("duration", "600"), CultureInfo.InvariantCulture);
string isolation = Get("isolation", "serializable");      // serializable | read_committed
bool forUpdate = Get("for-update", "false") == "true";      // SELECT ... FOR UPDATE inside the transfer
int maxRetries = int.Parse(Get("max-retries", "10"));
int payloadBytes = int.Parse(Get("payload-bytes", "256"));
string outDir = Get("out", "/out");
const ulong Seed = 1847;
const string Table = "workload_accounts";

IsolationLevel level = isolation == "read_committed" ? IsolationLevel.ReadCommitted : IsolationLevel.Serializable;
string readSql = $"SELECT id, balance, version, payload FROM {Table} WHERE id = @id";
string legReadSql = $"SELECT balance, version FROM {Table} WHERE id = @id" + (forUpdate ? " FOR UPDATE" : "");
string legUpdateSql = $"UPDATE {Table} SET balance = @b, version = version + 1 WHERE id = @id";

string ConnString(string host, string db) =>
    $"Host={host};Port={port};Username={user};Database={db};SSL Mode=Disable;Pooling=false;" +
    "Max Auto Prepare=16;Auto Prepare Min Usages=1;Timeout=30;Command Timeout=60;No Reset On Close=true";

string[] ids = new string[rows];
for (int i = 0; i < rows; i++)
    ids[i] = "6b1d0a47" + ((long)i).ToString("x16");

// ---- seed -------------------------------------------------------------------------------------
long balanceBaseline;
await using (NpgsqlConnection seed = new(ConnString(hosts[0], database)))
{
    await seed.OpenAsync();
    await Exec(seed, $"DROP TABLE IF EXISTS {Table}");
    await Exec(seed, $"CREATE TABLE {Table} (id text PRIMARY KEY, owner bigint NOT NULL, balance bigint NOT NULL, " +
                     "version bigint NOT NULL, payload text NOT NULL)");
    await Exec(seed, $"CREATE INDEX {Table}_owner ON {Table} (owner)");

    Random rng = new(1847);
    const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    int ownerBuckets = Math.Max(1, rows / 100);
    for (int start = 0; start < rows; start += 100)
    {
        await using NpgsqlBatch batch = new(seed);
        for (int i = start; i < Math.Min(rows, start + 100); i++)
        {
            char[] payload = new char[payloadBytes];
            for (int c = 0; c < payload.Length; c++)
                payload[c] = alphabet[rng.Next(alphabet.Length)];
            NpgsqlBatchCommand cmd = new($"INSERT INTO {Table} (id, owner, balance, version, payload) VALUES ($1, $2, $3, 0, $4)");
            cmd.Parameters.Add(new NpgsqlParameter { Value = ids[i] });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (long)(i % ownerBuckets) });
            cmd.Parameters.Add(new NpgsqlParameter { Value = 1_000_000L + rng.Next(1_000_000) });
            cmd.Parameters.Add(new NpgsqlParameter { Value = new string(payload) });
            batch.BatchCommands.Add(cmd);
        }
        await batch.ExecuteNonQueryAsync();
    }

    await Exec(seed, $"VACUUM ANALYZE {Table}");
    balanceBaseline = await ScalarLong(seed, $"SELECT SUM(balance) FROM {Table}");
    Console.WriteLine($"seeded {rows} rows, balance baseline {balanceBaseline}");
    Console.WriteLine("server: " + await ScalarString(seed, "SELECT version()"));
}

// ---- run --------------------------------------------------------------------------------------
Console.WriteLine($"workers {workers}, one connection each over {hosts.Length} hosts, isolation {isolation}, for-update {forUpdate}, " +
                  $"read {readPercent}%, warm-up {warmupSeconds}s, measure {measureSeconds}s");

bool measuring = false;
long completedLive = 0;
Program_Context.Current = new Program_Context
{
    Hosts = hosts,
    Ids = ids,
    ConnString = host => ConnString(host, database),
    ReadSql = readSql,
    LegReadSql = legReadSql,
    LegUpdateSql = legUpdateSql,
    Level = level,
    Rows = rows,
    Workers = workers,
    ReadPercent = readPercent,
    MaxRetries = maxRetries,
    MarkCompleted = () => { if (measuring) Interlocked.Increment(ref completedLive); },
};

Worker[] pool = new Worker[workers];
for (int w = 0; w < workers; w++)
    pool[w] = new Worker(w);
await Task.WhenAll(pool.Select(w => w.OpenAsync()));

long freq = Stopwatch.Frequency;
long warmupEnd = Stopwatch.GetTimestamp() + (long)(warmupSeconds * freq);
await Task.WhenAll(pool.Select(w => w.LoopAsync(warmupEnd)));

foreach (Worker w in pool)
    w.ResetMeasured();
Process self = Process.GetCurrentProcess();
self.Refresh();
TimeSpan clientCpu0 = self.TotalProcessorTime;
long serverCpu0 = ServerCpuUsec(serverCpuStat);
TimeSpan gcPause0 = GC.GetTotalPauseDuration();
long allocated0 = GC.GetTotalAllocatedBytes();
measuring = true;
DateTimeOffset measureStartUtc = DateTimeOffset.UtcNow;
long measureStart = Stopwatch.GetTimestamp();
long measureEnd = measureStart + (long)(measureSeconds * freq);

using CancellationTokenSource tickerStop = new();
List<string> intervals = ["second,completed"];
Task ticker = Task.Run(async () =>
{
    long last = 0;
    int second = 0;
    while (!tickerStop.IsCancellationRequested)
    {
        try { await Task.Delay(1000, tickerStop.Token); } catch (OperationCanceledException) { break; }
        long now = Interlocked.Read(ref completedLive);
        intervals.Add($"{++second},{now - last}");
        if (second % 30 == 0)
            Console.WriteLine($"  t+{second}s  {(now - last)} ops/s");
        last = now;
    }
});

await Task.WhenAll(pool.Select(w => w.LoopAsync(measureEnd)));
double measuredSeconds = Math.Min(measureSeconds, Stopwatch.GetElapsedTime(measureStart).TotalSeconds);
double wallSeconds = Stopwatch.GetElapsedTime(measureStart).TotalSeconds;
self.Refresh();
double clientCpuSeconds = (self.TotalProcessorTime - clientCpu0).TotalSeconds;
long serverCpu1 = ServerCpuUsec(serverCpuStat);
double serverCpuSeconds = serverCpu0 < 0 || serverCpu1 < 0 ? -1 : (serverCpu1 - serverCpu0) / 1e6;
double gcPauseSeconds = (GC.GetTotalPauseDuration() - gcPause0).TotalSeconds;
long allocatedBytes = GC.GetTotalAllocatedBytes() - allocated0;
DateTimeOffset measureEndUtc = DateTimeOffset.UtcNow;
tickerStop.Cancel();
await ticker;
measuring = false;

foreach (Worker w in pool)
    await w.CloseAsync();

// ---- reconcile --------------------------------------------------------------------------------
long balanceFinal, versionSum, rowCount;
await using (NpgsqlConnection check = new(ConnString(hosts[0], database)))
{
    await check.OpenAsync();
    balanceFinal = await ScalarLong(check, $"SELECT SUM(balance) FROM {Table}");
    versionSum = await ScalarLong(check, $"SELECT SUM(version)::INT8 FROM {Table}");
    rowCount = await ScalarLong(check, $"SELECT COUNT(*) FROM {Table}");
}

long committedAll = pool.Sum(w => w.CommittedAll);
long indeterminateAll = pool.Sum(w => w.IndeterminateAll);
long reads = pool.Sum(w => w.Reads);
long writes = pool.Sum(w => w.Writes);
long failed = pool.Sum(w => w.Failed);
long conflictsFinal = pool.Sum(w => w.ConflictFinal);
long retryAttempts = pool.Sum(w => w.RetryAttempts);
long retriedTxns = pool.Sum(w => w.RetriedTxns);
long completed = reads + writes;

double[] readLat = pool.SelectMany(w => w.ReadMs).Select(x => (double)x).ToArray();
double[] writeLat = pool.SelectMany(w => w.WriteMs).Select(x => (double)x).ToArray();
Array.Sort(readLat);
Array.Sort(writeLat);

bool versionsMatch = versionSum >= 2 * committedAll && versionSum <= 2 * (committedAll + indeterminateAll);
bool balanceConserved = balanceFinal == balanceBaseline;

var summary = new
{
    isolation,
    forUpdate,
    workers,
    rows,
    readPercent,
    measuredSeconds,
    measureStartUnix = measureStartUtc.ToUnixTimeMilliseconds() / 1000.0,
    measureEndUnix = measureEndUtc.ToUnixTimeMilliseconds() / 1000.0,
    completedOpsPerSecond = completed / measuredSeconds,
    readOpsPerSecond = reads / measuredSeconds,
    writeTxnsPerSecond = writes / measuredSeconds,
    completed,
    failed,
    conflictsFinal,
    retryAttempts,
    retriedTxns,
    retriesPerWrite = writes == 0 ? 0 : (double)retryAttempts / writes,
    clientCores = clientCpuSeconds / wallSeconds,
    clientCoreUsPerTxn = completed == 0 ? 0 : clientCpuSeconds * 1e6 / completed,
    serverCores = serverCpuSeconds < 0 ? -1 : serverCpuSeconds / wallSeconds,
    serverCoreUsPerTxn = serverCpuSeconds < 0 || completed == 0 ? -1 : serverCpuSeconds * 1e6 / completed,
    clientGcPauseFraction = gcPauseSeconds / wallSeconds,
    clientAllocatedKbPerTxn = completed == 0 ? 0 : allocatedBytes / 1024.0 / completed,
    clientServerGc = System.Runtime.GCSettings.IsServerGC,
    read = Percentiles(readLat),
    write = Percentiles(writeLat),
    reconciliation = new
    {
        rowCount,
        balanceBaseline,
        balanceFinal,
        balanceConserved,
        versionSum,
        committedTransfersWholeRun = committedAll,
        indeterminateWholeRun = indeterminateAll,
        versionsMatch,
        pass = balanceConserved && versionsMatch && rowCount == rows,
    },
};

Directory.CreateDirectory(outDir);
string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(outDir, "summary.json"), json);
File.WriteAllLines(Path.Combine(outDir, "intervals.csv"), intervals);
Console.WriteLine(json);
return summary.reconciliation.pass ? 0 : 2;

static object Percentiles(double[] sorted)
{
    double P(double q) => sorted.Length == 0 ? 0 : Math.Round(sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))], 3);
    return new { p50 = P(0.50), p90 = P(0.90), p95 = P(0.95), p99 = P(0.99), p999 = P(0.999), max = sorted.Length == 0 ? 0 : Math.Round(sorted[^1], 3) };
}

static long ServerCpuUsec(string path)
{
    if (path.Length == 0 || !File.Exists(path))
        return -1;

    foreach (string line in File.ReadLines(path))
    {
        if (line.StartsWith("usage_usec ", StringComparison.Ordinal))
            return long.Parse(line.AsSpan(11), CultureInfo.InvariantCulture);
    }

    return -1;
}

static async Task Exec(NpgsqlConnection conn, string sql)
{
    await using NpgsqlCommand cmd = new(sql, conn);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<long> ScalarLong(NpgsqlConnection conn, string sql)
{
    await using NpgsqlCommand cmd = new(sql, conn);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
}

static async Task<string> ScalarString(NpgsqlConnection conn, string sql)
{
    await using NpgsqlCommand cmd = new(sql, conn);
    return Convert.ToString(await cmd.ExecuteScalarAsync())!;
}

sealed class Worker
{
    private readonly int _index;
    private readonly Program_Context _ctx;
    private NpgsqlConnection? _conn;
    private ulong _rng;

    public long Reads, Writes, Failed, ConflictFinal, RetryAttempts, RetriedTxns, CommittedAll, IndeterminateAll;
    public List<float> ReadMs = new(1 << 16);
    public List<float> WriteMs = new(1 << 16);

    public Worker(int index)
    {
        _index = index;
        _ctx = Program_Context.Current!;
        _rng = 0x9E3779B97F4A7C15UL * (ulong)(index + 1) ^ 1847UL;
    }

    public async Task OpenAsync()
    {
        _conn = new NpgsqlConnection(_ctx.ConnString(_ctx.Hosts[_index % _ctx.Hosts.Length]));
        await _conn.OpenAsync();
    }

    public async Task CloseAsync()
    {
        if (_conn is not null)
            await _conn.DisposeAsync();
    }

    public void ResetMeasured()
    {
        Reads = Writes = Failed = ConflictFinal = RetryAttempts = RetriedTxns = 0;
        ReadMs.Clear();
        WriteMs.Clear();
    }

    private long NextLong(long bound)
    {
        // xorshift64*
        _rng ^= _rng >> 12;
        _rng ^= _rng << 25;
        _rng ^= _rng >> 27;
        return (long)((_rng * 0x2545F4914F6CDD1DUL) >> 1) % bound;
    }

    public async Task LoopAsync(long endTs)
    {
        int rows = _ctx.Rows;
        int workers = _ctx.Workers;
        long owned = (rows - _index + (workers - 1)) / workers;

        while (Stopwatch.GetTimestamp() < endTs)
        {
            long start = Stopwatch.GetTimestamp();
            if (NextLong(100) < _ctx.ReadPercent)
            {
                bool ok = await ReadAsync(NextLong(rows));
                if (ok)
                {
                    Reads++;
                    ReadMs.Add((float)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    _ctx.MarkCompleted();
                }
                else
                {
                    Failed++;
                }
            }
            else
            {
                long from = owned > 0 ? _index + (long)workers * NextLong(owned) : NextLong(rows);
                bool ok = await TransferAsync(from);
                if (ok)
                {
                    Writes++;
                    WriteMs.Add((float)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    _ctx.MarkCompleted();
                }
                else
                {
                    Failed++;
                }
            }
        }
    }

    private async Task<bool> ReadAsync(long row)
    {
        try
        {
            await using NpgsqlCommand cmd = new(_ctx.ReadSql, _conn);
            cmd.Parameters.AddWithValue("id", _ctx.Ids[row]);
            await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return false;
            if (reader.GetString(0) != _ctx.Ids[row])
                return false;
            _ = reader.GetInt64(1);
            _ = reader.GetInt64(2);
            _ = reader.GetString(3);
            return true;
        }
        catch (Exception)
        {
            await RecoverAsync();
            return false;
        }
    }

    private async Task<bool> TransferAsync(long fromIndex)
    {
        long rows = _ctx.Rows;
        ulong mixed = unchecked((ulong)fromIndex * 0x9E3779B97F4A7C15UL + 0xD1B54A32D192ED03UL);
        long toIndex = (long)(mixed % (ulong)rows);
        if (toIndex == fromIndex)
            toIndex = (toIndex + 1) % rows;
        (long low, long high) = fromIndex < toIndex ? (fromIndex, toIndex) : (toIndex, fromIndex);
        long lowDelta = low == fromIndex ? -1 : 1;

        for (int attempt = 1; attempt <= _ctx.MaxRetries; attempt++)
        {
            bool commitSubmitted = false;
            NpgsqlTransaction? tx = null;
            try
            {
                tx = await _conn!.BeginTransactionAsync(_ctx.Level);
                await LegAsync(tx, low, lowDelta);
                await LegAsync(tx, high, -lowDelta);
                commitSubmitted = true;
                await tx.CommitAsync();
                CommittedAll++;
                if (attempt > 1)
                {
                    RetryAttempts += attempt - 1;
                    RetriedTxns++;
                }
                return true;
            }
            catch (PostgresException ex) when (ex.SqlState is "40001" or "40P01")
            {
                // A definite abort: the server rolled the transaction back, including at COMMIT.
                try { if (tx is not null) await tx.RollbackAsync(); } catch { await RecoverAsync(); }
                await Task.Delay(Math.Min(attempt, 10));
            }
            catch (Exception)
            {
                if (commitSubmitted)
                    IndeterminateAll++;
                try { if (tx is not null) await tx.RollbackAsync(); } catch { }
                await RecoverAsync();
                return false;
            }
            finally
            {
                if (tx is not null)
                    await tx.DisposeAsync();
            }
        }

        RetryAttempts += _ctx.MaxRetries - 1;
        RetriedTxns++;
        ConflictFinal++;
        return false;
    }

    private async Task LegAsync(NpgsqlTransaction tx, long row, long delta)
    {
        long balance;
        await using (NpgsqlCommand read = new(_ctx.LegReadSql, _conn, tx))
        {
            read.Parameters.AddWithValue("id", _ctx.Ids[row]);
            await using NpgsqlDataReader reader = await read.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                throw new InvalidOperationException("transfer target row missing");
            balance = reader.GetInt64(0);
        }

        await using NpgsqlCommand update = new(_ctx.LegUpdateSql, _conn, tx);
        update.Parameters.AddWithValue("b", balance + delta);
        update.Parameters.AddWithValue("id", _ctx.Ids[row]);
        int modified = await update.ExecuteNonQueryAsync();
        if (modified != 1)
            throw new InvalidOperationException($"transfer UPDATE matched {modified} rows");
    }

    private async Task RecoverAsync()
    {
        try
        {
            if (_conn is not null && _conn.FullState.HasFlag(ConnectionState.Open) && !_conn.FullState.HasFlag(ConnectionState.Broken))
                return;
            if (_conn is not null)
                await _conn.DisposeAsync();
            await OpenAsync();
        }
        catch
        {
            await Task.Delay(100);
        }
    }
}

sealed class Program_Context
{
    public static Program_Context? Current;
    public required string[] Hosts;
    public required string[] Ids;
    public required Func<string, string> ConnString;
    public required string ReadSql, LegReadSql, LegUpdateSql;
    public required IsolationLevel Level;
    public required int Rows, Workers, ReadPercent, MaxRetries;
    public required Action MarkCompleted;
}
