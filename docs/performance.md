# Performance evidence

[Back to the README](../README.md). Terms: [glossary](glossary.md).

A reliability scenario asks if the cluster stayed correct. A *capacity* scenario asks how fast the cluster was. One
throughput number cannot answer this question. You must also know:

- Which node did the work.
- What still increased when the window closed.
- Which build gave the number.

Each scenario collects this evidence by default.

## What Caraxes collects

| Evidence | File | Contents |
|---|---|---|
| Node metrics | `node-metrics.csv` | The workload reads `/metrics` of each node during the run. Counter changes are cut to the measured window. Each node has its own series, so you can see, for example, that one leader did all writes. Needs `diagnostics: true` on the cluster (the default). |
| Bottleneck report | `bottleneck-report.md` | The work of each node, the batch density, the commit path, and the growth of backlogs. |
| Cluster facts | `cluster-facts.json` | For each node: the loaded Kahuna, Kommander, and Nixie versions, the readiness, the resolved configuration, and the location of the workload ranges. One `durabilityFingerprint` sums it up. Do not compare two runs whose fingerprints differ: they used different builds or durability settings. |
| Load-generator headroom | `client-resources.json` | The CPU, memory allocation, GC pauses, thread-pool queue, and in-flight requests of the load generator. A load generator without free CPU gives a flat curve that looks like a full cluster. |

The thread-pool queue is judged on its duration, not on its peak. The workload warns when the queue stays above 100
items for 5 s without a break, or is above 100 in more than 5% of the samples (p95). It reports the peak as one sample.
One peak in a long soak is normal after a fault heals.

```yaml
workload:
  node_metrics: true      # node metric series (default true)
  metrics_interval: 5s    # read interval, minimum 1s
  cluster_facts: true     # versions, readiness, configuration, ranges (default true)
settle_seconds: 30        # wait after seeding, before the measurement; 0 skips the wait
checks:
  require_client_headroom: true   # fail if the load generator was possibly the limit
  require_cluster_facts: true     # fail if the run cannot tell which build it measured
```

Both checks are `false` by default, so they do not change the verdict of a reliability scenario. Turn them on for a
capacity run. See [Checks](checks.md#checks-for-capacity-runs) for `require_quiet_host` and
`require_spread_leadership`.

`settle_seconds` starts after the seeding, not after the startup. A node reports ready long before leadership settles,
and the seeding creates the tables whose ranges must then get a place. The wait is best effort. If the cluster does not
settle, the run continues and the verdict records it.

## Steady disk regime

`precondition_device_gb: <GiB>` (a top-level key) writes that amount of synced data to the disk of the run directory
during the warm-up. It records the result in `precondition.json`.

The NVMe disk of the benchmark host takes the first 30 to 35 GB of a run into a fast write cache. After that, it is
slower: an fsync goes from 0.4 ms to 1.9 ms. It recovers only in idle time. The ballast fills the cache before the
measured window, so each run is in the same slow, steady state from its first second.

`p3c regime` reports the state. It refuses a run whose ballast finished after the start of the measurement
(`measureStartUtc`). Runs with ballast, runs without ballast, and tmpfs runs are three different groups. Compare runs
only within one group. Examples: `scenarios/disk-full.yml` and `scenarios/zone-failure.yml`.

## Baselines

One run gives one number. A baseline is a number with a known spread. Without the spread, you cannot tell a real
improvement from two runs of the same system. Use `--tag` so that repeated runs keep their results, and then combine
them:

```bash
for i in 1 2 3; do
  dotnet run --project Caraxes -- run --scenario scenarios/capacity-baseline.yml --tag r$i
done

CamusDB.Workload baseline --runs \
  runs/scenarios/capacity-baseline-r1/artifacts/run,\
  runs/scenarios/capacity-baseline-r2/artifacts/run,\
  runs/scenarios/capacity-baseline-r3/artifacts/run
```

The command reports the median, the minimum and maximum, and the coefficient of variation. It also gives the write p99
to keep as the latency budget.

- It refuses a set of runs that were not the same test.
- It does not use an invalid run in the statistics.
- Exit code 1 means no baseline: fewer than three usable runs, or a spread above 10%.

`scenarios/capacity-baseline.yml` is the baseline with no faults and all metrics. Run it before you change settings.

## Comparison of two runs

`CamusDB.Workload compare` refuses two runs whose workload, client version, or build fingerprint differ:

```bash
CamusDB.Workload compare \
  --baseline runs/scenarios/capacity-baseline-r2/artifacts/run \
  --candidate runs/scenarios/<later>/artifacts/run \
  --require-ratio 10.0 --require-ops 2100 --p99-budget-ms <frozen p99>
```

Exit code 3 means that the runs are not comparable. Exit code 1 means that a limit failed.
