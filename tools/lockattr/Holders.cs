using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

// Name the holder of each long contention wait from a trace that carries both the Contention keyword and
// dotnet-sampled-thread-time samples (Microsoft-DotNETCore-SampleProfiler).
static class Holders
{
    public static void Run(string path, string grep, double minMs, int frameCount)
    {
        string etlx = Path.ChangeExtension(path, ".etlx");
        if (!File.Exists(etlx)) TraceLog.CreateFromEventPipeDataFile(path, etlx);
        using TraceLog log = new(etlx);

        var open = new Dictionary<int, (string[] Stack, double T, ulong Owner)>();
        var waits = new List<(int Tid, double Start, double Stop, string Site, ulong Owner, DateTime StartUtc)>();
        var samples = new Dictionary<int, List<(double T, string[] Stack)>>(); // OS thread -> samples in time order
        long sampleCount = 0, matchingWaits = 0;

        foreach (TraceEvent e in log.Events)
        {
            if (e.ProviderName == "Microsoft-DotNETCore-SampleProfiler")
            {
                if (!samples.TryGetValue(e.ThreadID, out var l)) samples[e.ThreadID] = l = new();
                l.Add((e.TimeStampRelativeMSec, Program.Frames(e.CallStack(), il: false)));
                sampleCount++;
                continue;
            }
            if (e.ProviderName != "Microsoft-Windows-DotNETRuntime") continue;
            if (e.EventName.StartsWith("Contention/Start", StringComparison.Ordinal))
            {
                ulong owner = e.PayloadByName("LockOwnerThreadID") is { } o ? Convert.ToUInt64(o) : 0;
                open[e.ThreadID] = (Program.Frames(e.CallStack(), il: false), e.TimeStampRelativeMSec, owner);
            }
            else if (e.EventName.StartsWith("Contention/Stop", StringComparison.Ordinal) && open.Remove(e.ThreadID, out var s))
            {
                if (!s.Stack.Any(f => f.Contains(grep, StringComparison.Ordinal))) continue;
                matchingWaits++;
                double waitMs = e.PayloadByName("DurationNs") is double ns ? ns / 1e6 : e.TimeStampRelativeMSec - s.T;
                if (waitMs >= minMs) waits.Add((e.ThreadID, s.T, s.T + waitMs, Program.SiteOf(s.Stack).Site, s.Owner, e.TimeStamp.ToUniversalTime().AddMilliseconds(-waitMs)));
            }
        }

        double samplesPerThreadPerSec = 0;
        if (samples.Count > 0)
        {
            var busiest = samples.Values.MaxBy(l => l.Count)!;
            double span = (busiest[^1].T - busiest[0].T) / 1000;
            samplesPerThreadPerSec = span > 0 ? busiest.Count / span : 0;
        }
        Console.WriteLine($"{Path.GetFileName(path)}: {sampleCount:N0} samples over {samples.Count} threads (~{samplesPerThreadPerSec:F0}/s per thread); " +
                          $"{matchingWaits:N0} contentions matching '{grep}', {waits.Count} of them >= {minMs} ms");
        if (sampleCount == 0)
        {
            Console.WriteLine("no SampleProfiler samples (take the trace with --profile dotnet-sampled-thread-time to name holders); the long waits:");
            foreach (var w in waits.OrderBy(w => w.Start))
                Console.WriteLine($"  {w.StartUtc:yyyy-MM-ddTHH:mm:ss.fff}Z {w.Stop - w.Start,8:F1} ms  {w.Site}");
            return;
        }

        var byHolder = new Dictionary<string, (int Waits, double WaitMs, long Samples)>();
        int noHolder = 0;
        var holderLeaves = new Dictionary<string, long>(); // leaf frame of each holder sample: where the hold time goes
        Console.WriteLine();
        Console.WriteLine($"{"t (s)",8} {"wait ms",8}  {"waiter site",-62} holder (frames inside the wait)");
        foreach (var w in waits.OrderBy(w => w.Start))
        {
            // Candidate holders: other threads sampled inside the wait whose stack is in a frame containing grep and
            // that are not themselves blocked on a lock. Prefer the thread the event names as owner.
            var candidates = new Dictionary<int, List<string[]>>();
            foreach (var (tid, list) in samples)
            {
                if (tid == w.Tid) continue;
                foreach (var (t, st) in InWindow(list, w.Start, w.Stop))
                {
                    if (Blocked(st) || !st.Any(f => f.Contains(grep, StringComparison.Ordinal))) continue;
                    if (!candidates.TryGetValue(tid, out var c)) candidates[tid] = c = new();
                    c.Add(st);
                }
            }
            // ContentionStart's LockOwnerThreadID is the lock's managed thread id, not the OS thread id EventPipe stamps on
            // samples, and both are small numbers in a container, so it is not matched against the samples.
            int holderTid;
            if (candidates.Count > 0) holderTid = candidates.MaxBy(c => c.Value.Count).Key;
            else
            {
                // Fallback: nothing sampled inside a frame containing grep (a holder whose method was inlined into its
                // caller, or a hold too short for the sampling interval). List the app threads that were running.
                noHolder++;
                var running = new Dictionary<string, int>();
                foreach (var (tid, list) in samples)
                {
                    if (tid == w.Tid) continue;
                    foreach (var (t, st) in InWindow(list, w.Start, w.Stop))
                    {
                        if (Blocked(st) || Parked(st)) continue;
                        int a = Array.FindIndex(st, Program.IsApp);
                        if (a < 0) continue;
                        string k = Program.Short(st[a]);
                        running[k] = running.GetValueOrDefault(k) + 1;
                    }
                }
                string top3 = string.Join("; ", running.OrderByDescending(r => r.Value).Take(3).Select(r => $"{r.Key} x{r.Value}"));
                Console.WriteLine($"{w.Start / 1000,8:F2} {w.Stop - w.Start,8:F1}  {Trim(w.Site, 62),-62} (none inside {grep}; running app threads: {(top3.Length > 0 ? top3 : "none")})");
                continue;
            }

            var held = candidates[holderTid];
            foreach (string[] st in held)
            {
                string leaf = st.Length == 0 ? "?" : Program.Short(st[0]);
                holderLeaves[leaf] = holderLeaves.GetValueOrDefault(leaf) + 1;
            }
            string key = held.Count == 0 ? "(owner thread not sampled inside the wait)" : HolderKey(held.GroupBy(HolderKey).MaxBy(g => g.Count())!.First(), grep, frameCount);
            var agg = byHolder.GetValueOrDefault(key);
            byHolder[key] = (agg.Waits + 1, agg.WaitMs + (w.Stop - w.Start), agg.Samples + held.Count);
            string firstLine = key.Split('\n')[0];
            string others = candidates.Count > 1 ? $" (+{candidates.Count - 1} other thread(s) inside it)" : "";
            Console.WriteLine($"{w.Start / 1000,8:F2} {w.Stop - w.Start,8:F1}  {Trim(w.Site, 62),-62} tid {holderTid}, {held.Count} samples{others}: {firstLine}");
        }

        Console.WriteLine();
        Console.WriteLine($"holders of the {waits.Count} waits >= {minMs} ms ({waits.Count - noHolder} by sampled co-occurrence, {noHolder} unresolved):");
        foreach (var (key, v) in byHolder.OrderByDescending(kv => kv.Value.WaitMs))
        {
            Console.WriteLine($"  {v.Waits} waits, {v.WaitMs:N0} ms waited, {v.Samples} holder samples:");
            foreach (string f in key.Split('\n')) Console.WriteLine($"      {f}");
        }

        long leafTotal = holderLeaves.Values.Sum();
        if (leafTotal > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"leaf frames of the {leafTotal} holder samples:");
            foreach (var (leaf, c) in holderLeaves.OrderByDescending(kv => kv.Value).Take(12))
                Console.WriteLine($"  {100.0 * c / leafTotal,5:F1}%  {leaf}");
        }
    }

    static IEnumerable<(double T, string[] Stack)> InWindow(List<(double T, string[] Stack)> list, double from, double to)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (list[mid].T < from) lo = mid + 1; else hi = mid; }
        for (int i = lo; i < list.Count && list[i].T <= to; i++) yield return list[i];
    }

    // A thread parked on a wait primitive (not running, not holding anything for long).
    static bool Parked(string[] st)
    {
        int n = Math.Min(st.Length, 8);
        for (int i = 0; i < n; i++)
        {
            string f = st[i];
            if (f.Contains("ManualResetEventSlim.Wait") || f.Contains("LowLevelLifoSemaphore") || f.Contains("SemaphoreSlim.Wait") ||
                f.Contains("Monitor.Wait") || f.Contains("Thread.Sleep") || f.Contains("WaitHandle.Wait") || f.Contains("WaitSubsystem") ||
                f.Contains("Condition.Wait") || f.Contains("SocketAsyncEngine.EventLoop") || f.Contains("LowLevelMonitor") ||
                f.Contains(".Park") || f.Contains("WaitOneNoCheck"))
                return true;
        }
        return false;
    }

    // A thread parked on a lock: the lock implementation among its top frames.
    static bool Blocked(string[] st)
    {
        int n = Math.Min(st.Length, 8);
        for (int i = 0; i < n; i++)
        {
            string f = st[i];
            if (f.StartsWith("System.Threading.Lock.", StringComparison.Ordinal) || f.StartsWith("System.Threading.Monitor.", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // The innermost frame containing grep, then the frames above it (its callers), then the leaf for what it was doing.
    static string HolderKey(string[] st) => HolderKey(st, "", 0);
    static string HolderKey(string[] st, string grep, int callers)
    {
        int i = grep.Length == 0 ? -1 : Array.FindIndex(st, f => f.Contains(grep, StringComparison.Ordinal));
        if (i < 0) return string.Join("\n", st.Take(Math.Max(callers, 1)).Select(Program.Short));
        var lines = new List<string> { Program.Short(st[i]) + (i > 0 ? $"   [leaf: {Program.Short(st[0])}]" : "") };
        lines.AddRange(st.Skip(i + 1).Take(callers).Select(f => "  <- " + Program.Short(f)));
        return string.Join("\n", lines);
    }

    static string Trim(string s, int n) => s.Length <= n ? s : "…" + s[^(n - 1)..];
}
