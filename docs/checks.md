# Checks and verdict

[Back to the README](../README.md). Terms: [glossary](glossary.md).

After the workload, Caraxes checks the results and writes the verdict to `scenario.json`. The run passes only when all
checks pass. The `checks:` block of a scenario changes the rules. All of its keys have defaults.

## Checks in each scenario

These checks run in each scenario, for each workload kind:

1. **Reconciliation.** The workload compares the database contents with the answers that its clients got. Each
   workload kind has its own rules. See [Workloads](workloads.md).
2. **Node health** (`require_node_health`, default `true`). Each node must answer `/ping` during the measured window.
   A fault on the node, plus a recovery grace time, is the only exception. Caraxes does not trust the container state,
   because a node process can stop while its container stays up.
3. **Internal errors.** With no fault, one internal error fails the run. Under a fault, Caraxes accepts some known
   client-side errors, if reconciliation passes.
4. **Divergent apply** (`require_no_divergent_apply`, default `true`). See [below](#divergent-apply-check).
5. **Stale-base commit** (`require_no_stale_base_commit`, default `true`). See [below](#stale-base-commit-check).

## Fault recovery

For each fault, Caraxes compares the fault window in `timeline.jsonl` with the workload results for each second
(`intervals.csv`). It calculates:

- The peak error rate during the fault.
- Whether the workload continued to complete operations during the fault.
- The recovery time: the seconds from the heal until the error rate is almost zero again.

The results go to `analysis.md` and `scenario.json`. These rules use them:

```yaml
checks:
  max_recovery_seconds: 45                 # each healed fault must recover in this time
  min_recovered_throughput_fraction: 0.9   # and get back this fraction of its throughput before the fault (0 = off)
  require_recovery: true                   # a fault that does not recover fails the run
  require_progress_under_fault: true       # a fault window with 0 completed operations fails the run
  min_throughput_under_fault_fraction: 0   # minimum throughput inside a window, as a fraction of the median before the fault (0 = off)
  grade_recovery: true                     # false: report the recovery rules as NOT GRADED
```

`grade_recovery: false`, or `run --correctness-only`, is for a machine whose speed is not known, for example a CI
runner. It does not change the other checks.

`min_throughput_under_fault_fraction` is for a fault that is not an outage, for example a backup. For such a fault,
the cost is inside the window, not after the heal. If the throughput before the fault was measured while the host disk
was in its slow state, the verdict reports the window as not admissible.

## Divergent-apply check

Kahuna writes this log line when two committed log entries write different values to one key at one revision:

```text
Same-revision divergent apply for key … overwrites a different value already recorded at this revision
```

The second value replaces the first, so an acknowledged write is lost. Caraxes looks for this line in the node logs
after each run. One line fails the run. The lines go to `artifacts/run/divergent-applies.txt`.

## Stale-base commit check

Kahuna writes two log lines for a commit that used an old version of a row (a *stale base*). Caraxes grades each line
by how many nodes report it:

| Line | Fails the run when | Not graded when |
|---|---|---|
| `Stale-base veto arrived late for transaction … an acknowledged stale-base commit` | Two or more nodes report it for the same transaction and key. The write between the two revisions is lost. | One node reports it alone. A node that replays its log after a restart reports it for commits that its peers applied in order. |
| `Bundled commit of transaction … rejected at apply on partition P: bundled prepare for key … is not held by transaction …` | Exactly one node reports it. That node did not apply a commit that its peers applied. | More than one node reports it. |

The lines go to `artifacts/run/stale-base-commits.txt`.

Both log checks need the node logs (`capture_node_logs`, default `true`). Without the logs, the verdict says that the
check did not run. The check does not pass in silence. Set the key to `false` only for a run that reproduces the defect
on purpose.

## Checks during the run

`workload.scan_probe_interval: 5s` makes the workload run `SELECT COUNT(*)` on each node at this interval during the
measured window. It uses read-only connections that stay on that node. A count that is too low makes the run invalid.
A check after the run cannot see a row that is missing for a short time only. `workload.scan_probe_timeout` sets the
timeout in seconds. `tools/p3c/count-probe.sh` does the same check by hand, through REST, on a cluster that stays up.

## Checks that the test occurred (VACUOUS)

A run can pass without a test of its claim. For example, the fault can miss its target. These checks fail such a run
as VACUOUS:

| Key | Fails the run when | Page |
|---|---|---|
| `require_split` | No range of the workload's tables split during the workload. `split_tables` names other tables. | [Range splits](range-splits.md) |
| `require_replica_move` | No partition copy moved during the workload. | [Range splits](range-splits.md) |
| `min_committed_txns` | The history has fewer committed transactions than this number. | [Elle](elle.md) |

Some features have their own checks of this type: `schema_verify.require_resume` ([Schema changes](schema-changes.md))
and `ddl.require` ([Transactional DDL](ddl.md)).

## Checks for capacity runs

These checks are off by default. Turn them on for a run that measures speed. See
[Performance evidence](performance.md).

| Key | Fails the run when |
|---|---|
| `require_client_headroom` | The load generator was possibly the limit, not the cluster. |
| `require_cluster_facts` | The run cannot tell which build it measured. |
| `require_quiet_host` | Other work used the host before the run started. |
| `require_spread_leadership` | One node led most partitions when the measured window started. An even spread of requests does not show which node does the writes. |
