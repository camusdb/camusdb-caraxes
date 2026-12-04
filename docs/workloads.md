# Workloads

[Back to the README](../README.md). Terms: [glossary](glossary.md).

The `workload:` block of a scenario sets the SQL load. The `CamusDB.Workload` tool runs it in two steps: `init` loads
the dataset, and `run` sends the measured load. `kind` selects the shape of the load.

| `kind` | What it does | What the check finds | Page |
|---|---|---|---|
| `accounts` (default) | Read-modify-write on rows. Each worker has its own rows, so there are no conflicts. | Lost or wrong writes. | |
| `bank` | Transfers between two random rows. | Broken atomicity. | [below](#bank) |
| `fanout` | `bank` across many tables. | Broken atomicity across partitions. | [below](#fanout) |
| `tokens` | Deletes and inserts in one transaction. | Lost deletes, lost inserts, double spends, old index entries. | [below](#tokens) |
| `append` | Elle list-append transactions. | Isolation anomalies. | [Elle](elle.md) |
| `rw` | Elle read-write register transactions. | Isolation anomalies on point reads and writes. | [Elle](elle.md) |
| `predicate` | Reads of row groups by a condition. | Phantoms and write skew. | [Elle](elle.md) |
| `tpch` | The 22 TPC-H queries, read-only. | Wrong query answers. | [TPC-H](tpch.md) |
| `tpcc` | The TPC-C transaction mix. | Broken TPC-C consistency conditions. | [TPC-C](tpcc.md) |

A scenario can also add a `ddl:` block beside any kind. See [Transactional DDL](ddl.md).

## Common keys

| Key | Default | Meaning |
|---|---|---|
| `rows` | `100000` | Rows in the dataset. |
| `mode` | `open` | `open`: a fixed rate of `target_ops`. `closed`: each worker starts its next operation when its last one ends. |
| `target_ops` | `500` | Operations per second in `open` mode. |
| `workers` | `32` | Concurrent workers. |
| `read_percent`, `write_percent` | `60`, `40` | The mix of read and write operations. |
| `duration` | `60s` | The measured window. |
| `warmup` | `15s` | The time before the measured window. |
| `drain` | `10s` | The time after the measured window for operations to finish. |
| `locking`, `isolation` | the cluster values | The transaction settings of the workload. |
| `expect_faults` | `true` | Report conflicts and rate shortfalls as warnings, not as an invalid run. Give reconciliation an allowance for indeterminate commits. A scenario with faults needs this. |
| `request_timeout` | 10 s | The timeout of each request. |
| `scan_probe_interval` | off | Count the rows during the run. See [Checks](checks.md#checks-during-the-run). |

`Caraxes.Core/Scenario/WorkloadSpec.cs` lists all keys. The [Performance evidence](performance.md) page lists the
metric keys.

## `bank`

Each write is a transfer between two random rows of the whole dataset. Two transfers often touch the same row, so
there are real write conflicts. The workload retries a conflict a limited number of times.

Each transfer keeps the total balance the same and commits as one unit. Thus, `SUM(balance)` must be the same after
the run. A different sum shows an atomicity defect. This check is never waived, also under `expect_faults`. Example:
`scenarios/bank-kill.yml`.

## `fanout`

`fanout` is `bank` across many tables:

- `tables: N` cuts the rows into N blocks, one table for each block.
- Each transfer moves money between two **different** tables.
- `tables` must be at least 2 and not more than `rows`.

Each table is a separate key space, so N tables put write load on many partitions. With key-range sharding, this load
lets ranges split. See [Range splits](range-splits.md).

Reconciliation adds the `SUM(balance)` of each table, because the two parts of a transfer are in different tables. The
total must not change. This check is never waived.

## `tokens`

`tokens` is the bank test for deletes. The table `workload_tokens` has `tokens` rows (default 2,000), one row for each
slot.

Each write is a *move*, in one transaction:

1. Read the row of a slot through the slot index. The index is not unique.
2. `DELETE` that row. If another move deleted it first, the transaction starts again.
3. `INSERT` the next row of the slot, with the next generation number.

The key of the new row is a new key, the key just deleted, or the key that the previous move of the slot deleted. Each
read is a serializable read-only transaction that looks up one slot. It must find exactly one row.

The table has exactly `tokens` rows in each committed state. These checks are exact and never waived:

| When | Check |
|---|---|
| During the run | The scan probe also counts `workload_tokens`. More rows than `tokens` means that a deleted row is visible next to the new row. Fewer rows means a lost row. A read that finds 0 or 2 rows fails the run. |
| After the run | Each slot has exactly one row. Two rows mean a deleted row came back, or a double spend. No row means a lost insert. |
| After the run | The generation of each slot is between the committed moves and the committed moves plus the indeterminate moves. Lower means a lost move. Higher means a failed move that applied. |
| After the run | No two moves committed from the same generation, and the slot index has exactly the rows of the primary key. |

Only the conflict detection of the database on the deleted row prevents a double spend, because the index is not
unique. The workload compares the table with its journal, `token-ledger.csv`. The result goes to `reconciliation.json`
(`Tokens`).

Examples: `scenarios/tokens-preflight.yml`, `tokens-faults.yml`, `tokens-split.yml`, and `tokens-leader-churn.yml`
(leaders paused and killed each 25 s, with a scan probe each second).
