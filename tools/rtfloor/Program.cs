// Round-trip floor: how long one small request and its answer take between two processes on this host, by layer.
//
//   rtfloor server [--tcp-port 7001] [--grpc-port 7002] [--work-us 0]
//   rtfloor client --mode tcp-sync|tcp-async|grpc --host <name> [--conns 8] [--seconds 20] [--channels 1]
//                  [--request-bytes 100] [--response-bytes 160]
//
// tcp-sync   one blocking thread per connection on both sides: the kernel path and one thread wake-up each way.
// tcp-async  the same exchange with awaited socket calls: adds the socket engine and the thread-pool continuation.
// grpc       one duplex streaming call per "connection", ping-pong, all calls on --channels HTTP/2 connections:
//            adds HTTP/2 and gRPC on both sides. This is the shape of the driver's batch stream.
//
// --work-us makes the server spin that long before it answers, to stand in for a handler that keeps a core busy.
// The client prints round trips a second and the mean, p50 and p99 of one round trip in microseconds.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using RtFloor;

string Arg(string name, string fallback)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}

if (args.Length == 0)
{
    Console.Error.WriteLine("usage: rtfloor server|client ...");
    return 2;
}

int requestBytes = int.Parse(Arg("--request-bytes", "100"));
int responseBytes = int.Parse(Arg("--response-bytes", "160"));

if (args[0] == "server")
{
    int tcpPort = int.Parse(Arg("--tcp-port", "7001"));
    int grpcPort = int.Parse(Arg("--grpc-port", "7002"));
    Work.Ticks = long.Parse(Arg("--work-us", "0")) * Stopwatch.Frequency / 1_000_000;
    Work.ResponseBytes = responseBytes;

    // Raw TCP: the first byte of a connection picks the server's style, 'S' blocking or 'A' awaited.
    Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    listener.Bind(new IPEndPoint(IPAddress.Any, tcpPort));
    listener.Listen(512);
    _ = Task.Run(async () =>
    {
        while (true)
        {
            Socket s = await listener.AcceptAsync();
            s.NoDelay = true;
            byte[] kind = new byte[1];
            await s.ReceiveAsync(kind);
            if (kind[0] == (byte)'S')
                new Thread(() => ServeSync(s, requestBytes, responseBytes)) { IsBackground = true }.Start();
            else
                _ = ServeAsync(s, requestBytes, responseBytes);
        }
    });

    WebApplicationBuilder builder = WebApplication.CreateBuilder();
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.AddGrpc();
    builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(grpcPort, o => o.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2));
    WebApplication app = builder.Build();
    app.MapGrpcService<EchoService>();
    Console.WriteLine($"rtfloor server: tcp {tcpPort}, grpc {grpcPort}, work {Arg("--work-us", "0")} us");
    app.Run();
    return 0;
}

string mode = Arg("--mode", "tcp-sync");
string host = Arg("--host", "127.0.0.1");
int conns = int.Parse(Arg("--conns", "8"));
double seconds = double.Parse(Arg("--seconds", "20"));
int channels = int.Parse(Arg("--channels", "1"));
long warmupTicks = 3 * Stopwatch.Frequency;
long endAt = Stopwatch.GetTimestamp() + warmupTicks + (long)(seconds * Stopwatch.Frequency);
long measureFrom = Stopwatch.GetTimestamp() + warmupTicks;
List<long>[] samples = new List<long>[conns];
for (int i = 0; i < conns; i++) samples[i] = new List<long>(1 << 20);

void Record(int conn, long start)
{
    long now = Stopwatch.GetTimestamp();
    if (start >= measureFrom)
        samples[conn].Add(now - start);
}

Socket Connect(char kind)
{
    Socket s = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
    s.Connect(Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork), int.Parse(Arg("--tcp-port", "7001")));
    s.Send(new[] { (byte)kind });
    return s;
}

if (mode == "tcp-sync")
{
    Thread[] threads = new Thread[conns];
    for (int c = 0; c < conns; c++)
    {
        int conn = c;
        threads[c] = new Thread(() =>
        {
            Socket s = Connect('S');
            byte[] req = new byte[requestBytes], resp = new byte[responseBytes];
            while (Stopwatch.GetTimestamp() < endAt)
            {
                long start = Stopwatch.GetTimestamp();
                s.Send(req);
                Wire.ReadExactly(s, resp);
                Record(conn, start);
            }
            s.Close();
        });
        threads[c].Start();
    }
    foreach (Thread t in threads) t.Join();
}
else if (mode == "tcp-async")
{
    await Task.WhenAll(Enumerable.Range(0, conns).Select(conn => Task.Run(async () =>
    {
        Socket s = Connect('A');
        byte[] req = new byte[requestBytes], resp = new byte[responseBytes];
        while (Stopwatch.GetTimestamp() < endAt)
        {
            long start = Stopwatch.GetTimestamp();
            await s.SendAsync(req);
            await Wire.ReadExactlyAsync(s, resp);
            Record(conn, start);
        }
        s.Close();
    })));
}
else
{
    GrpcChannel[] pool = Enumerable.Range(0, channels).Select(_ => GrpcChannel.ForAddress(
        $"http://{host}:{Arg("--grpc-port", "7002")}",
        new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true } })).ToArray();
    ByteString payload = ByteString.CopyFrom(new byte[requestBytes]);
    await Task.WhenAll(Enumerable.Range(0, conns).Select(conn => Task.Run(async () =>
    {
        Echo.EchoClient client = new(pool[conn % pool.Length]);
        using AsyncDuplexStreamingCall<Msg, Msg> call = client.Stream();
        Msg req = new() { Id = conn, Payload = payload };
        while (Stopwatch.GetTimestamp() < endAt)
        {
            long start = Stopwatch.GetTimestamp();
            await call.RequestStream.WriteAsync(req);
            await call.ResponseStream.MoveNext(CancellationToken.None);
            Record(conn, start);
        }
        await call.RequestStream.CompleteAsync();
    })));
}

long[] all = samples.SelectMany(s => s).ToArray();
Array.Sort(all);
double us = 1_000_000.0 / Stopwatch.Frequency;
Console.WriteLine(
    $"{mode,-9} conns {conns,3} channels {channels} : {all.Length / seconds,9:N0} round trips/s  mean {all.Average() * us,6:F1} us  " +
    $"p50 {all[all.Length / 2] * us,6:F1}  p99 {all[(int)(all.Length * 0.99)] * us,6:F1}");
return 0;

static void ServeSync(Socket s, int requestBytes, int responseBytes)
{
    byte[] req = new byte[requestBytes], resp = new byte[responseBytes];
    try
    {
        while (true)
        {
            Wire.ReadExactly(s, req);
            Work.Spin();
            s.Send(resp);
        }
    }
    catch { s.Dispose(); }
}

static async Task ServeAsync(Socket s, int requestBytes, int responseBytes)
{
    byte[] req = new byte[requestBytes], resp = new byte[responseBytes];
    try
    {
        while (true)
        {
            await Wire.ReadExactlyAsync(s, req);
            Work.Spin();
            await s.SendAsync(resp);
        }
    }
    catch { s.Dispose(); }
}

static class Wire
{
    public static void ReadExactly(Socket s, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = s.Receive(buffer, read, buffer.Length - read, SocketFlags.None);
            if (n == 0) throw new IOException("closed");
            read += n;
        }
    }

    public static async Task ReadExactlyAsync(Socket s, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await s.ReceiveAsync(buffer.AsMemory(read));
            if (n == 0) throw new IOException("closed");
            read += n;
        }
    }
}

static class Work
{
    public static long Ticks;
    public static int ResponseBytes;

    public static void Spin()
    {
        if (Ticks == 0) return;
        long until = Stopwatch.GetTimestamp() + Ticks;
        while (Stopwatch.GetTimestamp() < until) { }
    }
}

sealed class EchoService : Echo.EchoBase
{
    public override async Task Stream(IAsyncStreamReader<Msg> requestStream, IServerStreamWriter<Msg> responseStream, ServerCallContext context)
    {
        ByteString payload = ByteString.CopyFrom(new byte[Work.ResponseBytes]);
        await foreach (Msg req in requestStream.ReadAllAsync())
        {
            Work.Spin();
            await responseStream.WriteAsync(new Msg { Id = req.Id, Payload = payload });
        }
    }
}
