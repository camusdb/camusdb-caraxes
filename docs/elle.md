# Elle history checks

[Back to the README](../README.md). Terms: [glossary](glossary.md).

[Elle](https://github.com/jepsen-io/elle) is the transaction checker of Jepsen. A workload records each transaction
attempt in a history. Elle then looks for cycles in the dependencies between the transactions. A cycle shows an
isolation anomaly: a lost update, write skew, read skew, or an aborted or dirty read. A check of a conserved sum, as in
`bank`, cannot see these anomalies.

Three workload kinds write an Elle history:

| `kind` | Elle model | What it tests |
|---|---|---|
| `append` | list-append | Transactions that read lists and append values to them. |
| `rw` | rw-register | Point reads and blind writes of single rows. |
| `predicate` | rw-register | Reads of row groups by a condition (`WHERE`). Finds phantoms and write skew. |

## Quick start

```bash
tools/elle/build.sh     # one time: builds the elle-cli jar in Docker (Java is not necessary on the host)
tools/elle/validate.sh  # checks the jar against histories whose verdicts are known
dotnet run --project Caraxes -- run --scenario scenarios/append-smoke.yml
```

## The checker

- `build.sh` builds elle-cli from source, at the commit that uses Elle 0.2.8. It refuses a jar with a different Elle
  version. Elle 0.2.7, in the last elle-cli release, has a safety defect in its rw-register checker.
- `validate.sh` runs the jar on the histories in `tools/elle/fixtures/`. Each history has a known anomaly (G1a, G1b,
  G1c, G2-item, write skew, phantom, wrong order) or none. Each verdict must agree. The nightly workflows run it before
  they run a scenario.
- The check runs `java` in the `eclipse-temurin:21-jdk` image, so the host needs Docker only. It must be a JDK image:
  elle-cli needs the `jdk.random` module, which the JRE image does not have.

The workload writes the history to `artifacts/run/history.edn`. After the teardown, Caraxes checks it and writes to
`artifacts/run/`:

- `elle-result.json`: the full analysis of elle-cli.
- `elle/`: for a failed history, the explanation of each anomaly.
- `elle.json`: the count of committed transactions, the rate, and the `txn_mode`.

The scenario passes only when Elle returns `valid? true`. `false` fails it. `unknown` also fails it: it means that the
cycle search timed out, and elle-cli then exits with code 0.

## Settings

```yaml
workload:
  kind: append
  append_keys: 8                  # lists in use at one time; fewer lists give more conflicts (default 10)
  append_max_writes_per_key: 64   # appends to one list before the slot uses a new list (default 64)
  append_max_txn_length: 4        # maximum steps in a transaction (default 4)
  read_percent: 20                # read-only transactions
  write_percent: 80
elle:
  consistency_models: ""          # default: serializable, or read-committed for read_committed runs
  anomalies: ""                   # more anomalies to look for, for example G1a,G1b
  cycle_search_timeout_ms: 0      # 0 = the elle-cli default (1000); increase it if the verdict is unknown
  heap_mb: 0                      # JVM -Xmx; 0 = the JVM default
  plots: false                    # cycle diagrams; needs an image with Graphviz
  gated: true                     # false: report Elle findings as MEASURED, NOT GATED
```

The default model is `serializable`, not `strict-serializable`, because a read-only snapshot can be older than a write
that already returned. Set `consistency_models: strict-serializable` to test real-time order.

The workload still loads and checks the main dataset. The Elle workloads use their own tables and do not change it.

## `rw` and `predicate`

These workloads usually run with no faults, on one node, with one client. Experience with other databases shows that
most isolation defects occur in such simple conditions.

`rw` settings:

| Key | Default | Meaning |
|---|---|---|
| `rw_keys` | `10` | Registers in use at one time. |
| `rw_max_writes_per_key` | `32` | Writes to one register before the slot uses a new key. |
| `rw_max_txn_length` | `4` | Steps in a transaction. 1 in `autocommit` mode. |
| `rw_key_type` | `int64` | The type of the primary key: `int64`, `string`, or `numeric`. Each type has its own table. |
| `rw_access` | `pk` | How to find the row: `pk` (the primary key), `secondary` (a scan with a filter on a copy of the key with no index), `index` (an indexed copy of the key), or `join` (through a reference table). |

On the `pk` and `join` paths, each write is an `UPSERT`. On the other paths, it is an `UPDATE` by the copy column,
plus an `INSERT` if no row matched.

`predicate` settings:

- `predicate_read` selects the condition: `WHERE grp = @g` with an index, `WHERE grp2 = @g` with a scan, or
  `WHERE k BETWEEN lo AND hi` on the primary key.
- `predicate_group_size` is the number of keys in a group. The workload records a group read as one read for each key:
  the value of a key that is present, or `nil` for a key that is absent. Elle can then see a phantom and write skew.
- In an explicit or pipelined transaction, each group read also runs `COUNT(*)` with the same condition. Under
  serializable isolation, the count must equal the number of rows read.
- The workload never deletes rows. The `tokens` workload tests deletes.

Settings for all three Elle kinds:

| Key | Default | Meaning |
|---|---|---|
| `txn_mode` | `explicit` | `explicit`: BEGIN, one request for each statement, COMMIT. `autocommit`: each statement is its own transaction. `pipeline`: all statements in pipelined frames. `rw_access` `secondary` and `index` cannot use `pipeline`. |
| `elle_key_distribution` | `exponential` for `rw` and `predicate`, `uniform` for `append` | `exponential`: the first key gets about half of the steps, as in Jepsen. |
| `stop_after_completed` | `0` | End the measured window after this number of operations. 0 = run for the full `duration`. |
| `checks.min_committed_txns` | none | Fail the run as VACUOUS when the history has fewer committed transactions. |

## Limits of rw-register

Each written value is unique. Each register starts as `nil`. A transaction that reads a key and then writes it fixes
the order of those two versions. Caraxes does not use the Elle options that assume a key order from real time or from
the client process. Thus, Elle does not report an old read that has no other link. The final-state check and the
strict-serializable model find such reads.

## Final-state check

After the writers stop, the workload reads each key that it used, and compares it with its record of each write. The
result goes to `reconciliation.json`.

- A list must have each acknowledged append exactly one time. A missing append is lost.
- A register must hold a value from an acknowledged or indeterminate write. It must not hold a value that the server
  refused, or a value that no write made.
- Each key is read through the primary key and through the indexed copy (and through the join on the `join` path). A
  difference is an access-path mismatch.
- A row count over the key range of the run finds extra rows that no point read sees, for example a duplicate primary
  key.
- An indeterminate write can be present or absent.
- A *real-time stale final* is a final value that a later acknowledged write should have replaced. The verdict reports
  the count. It fails the run only under a `strict-serializable` claim.

## Anomalies by isolation level

| Level | Fails the run | Reported only |
|---|---|---|
| Read committed | G0, G1a, G1b, G1c | G-single, G2-item, non-repeatable reads, the predicate `COUNT(*)` rule |
| Serializable | All of the above, plus G-single, G2-item, G2, internal anomalies, lost update, and the `COUNT(*)` rule | Real-time order |
| All levels | The final-state findings | |

`elle.gated: false` reports the Elle findings, the count rule, and the real-time rule as `MEASURED, NOT GATED`. Use it
for a scenario whose claim CamusDB does not make.

## Matrix files and workflows

- `scenarios/matrix-elle-{append,rw,predicate}-n{1,3}.yml`: each file runs locking × isolation × `txn_mode` (12 cells
  of 60 s). The `n1` files use one node at replication factor 1. The `n3` files use three nodes at factor 3.
- `.github/workflows/nightly-elle.yml` runs the six files each night. It also runs the four single-node kill scenarios
  `scenarios/rw-kill-rf1-*.yml`, one for each combination of `wal_sync_writes` and `wal_single_fsync_commit`. The two
  without synchronous writes are not gated.
- `scenarios/matrix-elle-volume-*.yml`: the same cells, each until one million committed transactions.
  `.github/workflows/weekly-elle-volume.yml` runs one of these files each week, one cell for each job.

See [Matrix sweeps](matrix.md).
