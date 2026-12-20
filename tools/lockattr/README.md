# lockattr — attribute a node's lock contention from EventPipe Contention events

`dotnet_monitor_lock_contentions_total` counts one runtime `ContentionStart` event each time a thread finds a
`Monitor` / `System.Threading.Lock` held and has to wait. A trace of only that keyword gives every one of those
events with the waiter's stack and its wait (`ContentionStop.DurationNs`). It is cheap next to
`dotnet-sampled-thread-time`, because nothing suspends the runtime, so the traced load runs nearly unperturbed.

`tools/p3c/contention-trace.sh` takes the traces: two 60 s windows of all three nodes at once inside a tmpfs run's
measured window, with a `/metrics` scrape of each node before and after (`EXTRA`, `DURATION` and `SECOND_AT` change
the session, the window length and the second window; see the script's header). This tool reads them.

```sh
dotnet run -c Release --project tools/lockattr -- <dir>/w1-camus*.nettrace --ops <ops completed in the window>
dotnet run -c Release --project tools/lockattr -- <dir>/w1-camus2.nettrace --chains 3 --frames 9   # call chains
dotnet run -c Release --project tools/lockattr -- <trace> --grep PartitionDurabilityTracker          # one component
dotnet run -c Release --project tools/lockattr -- <trace> --il                                       # sites by IL offset
dotnet run -c Release --project tools/lockattr -- <trace> --holders PartitionDurabilityTracker --min-ms 10  # who held it
```

- **Site** is the first frame above the lock machinery (`Monitor`, `Lock`, and on .NET 9+ the
  `NativeRuntimeEventSource` frame the managed `Lock` raises the event from): the method that holds the `lock`
  statement, or the BCL type whose internal lock it is. The first CamusDB/Kahuna/Kommander/Solarium frame is printed
  beside it, so a BCL site is tied to its caller.
- **Check the count against the counter**: the event count of a window should match the sum of the counter's
  deltas between the scrapes, to within the scrapes bracketing slightly more time (0.8% on 2026-12-20).
- **A site with no `lock` in its source** holds a callee the JIT inlined, a guarded-devirtualized delegate target
  included. `--il` keys each site by the IL offset of the frame (from the IL-to-native maps of the rundown
  dotnet-trace takes at the end). Decode the IL at that offset in the assembly the node loads (`lib/net11.0/...`)
  to name the call. On 2026-12-20 `DurableTransactionFinalizer.FinalizeAsync @IL_0x0284` was the
  `recordDecisionLatencyMs` delegate, i.e. `FinalizeLatencyEstimator.Record`.
- **The waiter's stack does not name the holder.** Take the traces with
  `EXTRA="--profile dotnet-sampled-thread-time"` (per-thread stack samples in the same session) and run
  `lockattr <trace> --holders <frame substring> --min-ms N`. For every wait of N ms or more whose stack has that
  frame, it names the thread sampled inside a frame with that substring, and not blocked on a lock, during the wait.
  It groups the holders by stack, then breaks the holder samples down by leaf frame (where the hold time goes).
  The event's `LockOwnerThreadID` is the lock's managed thread id, not the OS thread id on the samples, and the two
  collide in a container, so it is not used. Without samples, `--holders` lists the long waits with UTC times, to
  line them up with `intervals.csv`. The sampler suspends the runtime per sample and slows the node, so read such a
  run for who holds the lock, not for how long.
- Converting a trace the first time caches `<trace>.etlx` beside it. Delete it when you are done.
