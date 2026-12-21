// Attribute the lock contention of CamusDB nodes from EventPipe traces of the runtime's Contention keyword.
// The events are the ones dotnet_monitor_lock_contentions_total counts: one ContentionStart each time a thread finds a
// Monitor / System.Threading.Lock held and has to wait, then a ContentionStop with the wait (DurationNs).
//
// usage: lockattr <a.nettrace> [<b.nettrace> ...] [--ops N] [--top N] [--frames N] [--chains N] [--grep <substring>] [--il]
//        lockattr <a.nettrace> --holders <substring> [--min-ms N] [--frames N]
//   --ops N      operations the workload completed over the traced window (all nodes), to print per-1k-op rates
//   --top N      sites to list (default 25)
//   --frames N   frames of each call chain to print above the site (default 8)
//   --chains N   call chains to print under each of the first sites (default 3; 0 = none)
//   --grep S     only contentions whose stack has a frame containing S
//   --il         key each site by the IL offset the JIT's IL-to-native map gives for it ("Method @IL_0x01A2"), to find
//                which call of a method holds the lock when the locking callee was inlined into it (decode the IL at
//                that offset in the assembly; the rundown that dotnet-trace takes at the end carries the maps)
//   --holders S  (one trace) with --min-ms N (default 20): for every contention wait whose stack has a frame containing S and that
//                lasted at least N ms, name the thread that held the lock. Needs a trace that also carries
//                dotnet-sampled-thread-time samples. The holder is the thread whose samples inside the wait show it in
//                a frame containing S without being blocked on a lock itself (the event's LockOwnerThreadID is a
//                managed thread id, which the OS thread ids on the samples cannot be matched against).
//
// Take the traces with:  dotnet-trace collect -p 1 --providers Microsoft-Windows-DotNETRuntime:0x4000:4 --duration ...
// (add --profile dotnet-sampled-thread-time for --holders), or with tools/p3c/contention-trace.sh.
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

var files = new List<string>();
double? ops = null; int top = 25, frameCount = 8, chainCount = 3; string? grep = null; bool il = false; string? holders = null; double minMs = 20;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--ops") ops = double.Parse(args[++i]);
    else if (args[i] == "--top") top = int.Parse(args[++i]);
    else if (args[i] == "--frames") frameCount = int.Parse(args[++i]);
    else if (args[i] == "--chains") chainCount = int.Parse(args[++i]);
    else if (args[i] == "--grep") grep = args[++i];
    else if (args[i] == "--il") il = true;
    else if (args[i] == "--holders") holders = args[++i];
    else if (args[i] == "--min-ms") minMs = double.Parse(args[++i]);
    else files.Add(args[i]);
}
if (files.Count == 0) { Console.Error.WriteLine("usage: lockattr <file.nettrace>... [--ops N] [--top N] [--frames N] [--chains N] [--grep S] [--il] | <file.nettrace> --holders S [--min-ms N]"); return 1; }

if (holders != null)
{
    if (files.Count > 1) Console.Error.WriteLine($"--holders reads one trace; reading {files[0]} only");
    Holders.Run(files[0], holders, minMs, frameCount);
    return 0;
}

var sites = new Dictionary<string, Site>();
long starts = 0, stops = 0, unpaired = 0, native = 0, filtered = 0;
double totalWaitMs = 0, traceSeconds = 0;
var perFile = new List<string>();

foreach (string path in files)
{
    string etlx = Path.ChangeExtension(path, ".etlx");
    if (!File.Exists(etlx)) TraceLog.CreateFromEventPipeDataFile(path, etlx);
    using TraceLog log = new(etlx);
    var open = new Dictionary<int, (string[] Stack, double T)>(); // thread -> pending ContentionStart
    long fileStarts = 0; double fileWaitMs = 0, first = double.MaxValue, last = 0;

    foreach (TraceEvent e in log.Events)
    {
        if (e.ProviderName != "Microsoft-Windows-DotNETRuntime") continue;
        if (e.EventName.StartsWith("Contention/Start", StringComparison.Ordinal))
        {
            first = Math.Min(first, e.TimeStampRelativeMSec); last = Math.Max(last, e.TimeStampRelativeMSec);
            starts++; fileStarts++;
            if (e.PayloadByName("ContentionFlags") is byte flags && flags == 1) native++;
            open[e.ThreadID] = (Frames(e.CallStack(), il), e.TimeStampRelativeMSec);
        }
        else if (e.EventName.StartsWith("Contention/Stop", StringComparison.Ordinal))
        {
            stops++;
            if (!open.Remove(e.ThreadID, out var s)) { unpaired++; continue; }
            double waitMs = e.PayloadByName("DurationNs") is double ns ? ns / 1e6 : e.TimeStampRelativeMSec - s.T;
            if (grep != null && !s.Stack.Any(f => f.Contains(grep, StringComparison.Ordinal))) { filtered++; continue; }
            totalWaitMs += waitMs; fileWaitMs += waitMs;
            (string site, string app) = SiteOf(s.Stack);
            if (!sites.TryGetValue(site, out var st)) sites[site] = st = new Site();
            st.Count++; st.WaitMs += waitMs; st.MaxMs = Math.Max(st.MaxMs, waitMs);
            st.Apps[app] = st.Apps.GetValueOrDefault(app) + 1;
            string chain = string.Join("\n", Chain(s.Stack, frameCount));
            st.Chains[chain] = st.Chains.GetValueOrDefault(chain) + 1;
        }
    }
    unpaired += open.Count;
    double secs = last > first ? (last - first) / 1000 : 0;
    traceSeconds = Math.Max(traceSeconds, secs);
    perFile.Add($"  {Path.GetFileName(path)}: {fileStarts:N0} contentions over {secs:F1} s ({fileStarts / Math.Max(secs, 1e-9):N0}/s), wait {fileWaitMs:N0} ms");
}

long counted = sites.Values.Sum(s => s.Count);
Console.WriteLine($"{files.Count} trace(s), longest {traceSeconds:F1} s: {starts:N0} ContentionStart, {stops:N0} ContentionStop, {unpaired} unpaired, {native} native-flagged" +
                  (grep != null ? $", {filtered:N0} filtered out by --grep" : ""));
foreach (string l in perFile) Console.WriteLine(l);
Console.WriteLine($"attributed {counted:N0} contentions, total wait {totalWaitMs:N0} ms (mean {totalWaitMs * 1000 / Math.Max(counted, 1):F0} us)" +
                  (ops is double o ? $"; per 1k ops: {counted * 1000 / o:F2} contentions, {totalWaitMs * 1000 / o:F1} ms wait" : ""));
Console.WriteLine();
Console.WriteLine($"{"count",9} {"share",6} {"wait ms",9} {"mean us",8} {"max ms",7}  {(ops != null ? "per1k  " : "")}site  <-  first CamusDB/Kahuna/Kommander/Solarium frame");
int rank = 0;
foreach (var (site, st) in sites.OrderByDescending(kv => kv.Value.Count).Take(top))
{
    rank++;
    string app = st.Apps.OrderByDescending(a => a.Value).First().Key;
    string more = st.Apps.Count > 1 ? $" (+{st.Apps.Count - 1} more)" : "";
    Console.WriteLine($"{st.Count,9:N0} {100.0 * st.Count / counted,5:F1}% {st.WaitMs,9:N0} {st.WaitMs * 1000 / st.Count,8:F0} {st.MaxMs,7:F1}  " +
                      (ops is double o2 ? $"{st.Count * 1000 / o2,5:F2}  " : "") + $"{site}  <-  {app}{more}");
    if (rank <= Math.Min(top, 8) && chainCount > 0)
    {
        foreach (var (chain, n) in st.Chains.OrderByDescending(c => c.Value).Take(chainCount))
        {
            Console.WriteLine($"{"",17}x{n:N0} ({100.0 * n / st.Count:F0}% of site):");
            foreach (string f in chain.Split('\n')) Console.WriteLine($"{"",21}{f}");
        }
    }
}
return 0;

// Leaf-first method names of a call stack.
public partial class Program
{
internal static string[] Frames(TraceCallStack? cs, bool il)
{
    var frames = new List<string>();
    for (; cs != null; cs = cs.Caller)
    {
        var m = cs.CodeAddress.Method;
        string name = m != null ? m.FullMethodName : (cs.CodeAddress.ModuleName is { Length: > 0 } mn ? mn + "!?" : "?");
        if (il && m != null && !IsLockMachinery(name))
        {
            int p = name.IndexOf('(');
            name = (p > 0 ? name[..p] : name) + $" @IL_0x{cs.CodeAddress.ILOffset:X4}";
        }
        frames.Add(name);
    }
    return frames.ToArray();
}

// The frames of the lock implementation itself, which every contention passes through.
internal static bool IsLockMachinery(string f) =>
    f.StartsWith("System.Threading.Monitor", StringComparison.Ordinal) || f.StartsWith("System.Threading.Lock", StringComparison.Ordinal) ||
    f.StartsWith("System.Threading.SpinWait", StringComparison.Ordinal) || f.StartsWith("System.Threading.ObjectHeader", StringComparison.Ordinal) ||
    f.StartsWith("System.Threading.Thread.", StringComparison.Ordinal) || f.EndsWith("!?", StringComparison.Ordinal) || f == "?" ||
    // On .NET 9+ the managed System.Threading.Lock raises ContentionStart itself, so the event source is the leaf frame.
    f.StartsWith("System.Diagnostics.Tracing.", StringComparison.Ordinal);

internal static bool IsApp(string f) =>
    f.StartsWith("CamusDB", StringComparison.Ordinal) || f.StartsWith("Kahuna", StringComparison.Ordinal) ||
    f.StartsWith("Kommander", StringComparison.Ordinal) || f.StartsWith("Solarium", StringComparison.Ordinal) ||
    f.StartsWith("Nixie", StringComparison.Ordinal);

internal static string Short(string f)
{
    int p = f.IndexOf('(');
    return p > 0 ? f[..p] : f;
}

// site = the first frame above the lock machinery (the method that holds the lock statement, or the BCL type whose
// internal lock it is); app = the first frame of our own code at or above the site, so a BCL site is tied to its caller.
internal static (string Site, string App) SiteOf(string[] st)
{
    int i = 0;
    while (i < st.Length && IsLockMachinery(st[i])) i++;
    if (i >= st.Length) return ("(no managed frame above the lock)", "-");
    string site = Short(st[i]);
    for (int j = i; j < st.Length; j++)
        if (IsApp(st[j])) return (site, Short(st[j]));
    return (site, "(no app frame)");
}

internal static IEnumerable<string> Chain(string[] st, int n)
{
    int i = 0;
    while (i < st.Length && IsLockMachinery(st[i])) i++;
    return st.Skip(i).Take(n).Select(Short);
}
}

sealed class Site
{
    public long Count;
    public double WaitMs, MaxMs;
    public Dictionary<string, long> Apps = new();
    public Dictionary<string, long> Chains = new();
}
