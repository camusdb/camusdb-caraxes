# TPC-C workload (`tpcc`)

[Back to the README](../README.md). Terms: [glossary](glossary.md).

TPC-C is a standard benchmark of order-entry transactions. `kind: tpcc` runs its five transactions in the standard mix
over its nine tables:

| Transaction | Share | Writes |
|---|---|---|
| New-Order | 45% | yes |
| Payment | 43% | yes |
| Order-Status | 4% | no |
| Delivery | 4% | yes |
| Stock-Level | 4% | no |

The workload measures the latency of each transaction. It checks the consistency conditions of the specification
before and after the run.

```yaml
workload:
  kind: tpcc
  tpcc_warehouses: 4       # default 1
  tpcc_scale: 0.1          # fraction of the specified table sizes, 0.01 to 1; default 1
  workers: 4               # worker i uses warehouse i mod tpcc_warehouses
  read_percent: 0          # required: the workload has its own mix
  write_percent: 100
  duration: 10m
```

## Data

`init` loads the initial data of clause 4.3.3 from a seeded generator in `CamusDB.Workload`. The rows go in as
multi-row `INSERT` statements over `tpcc_load_connections` connections (default 8).

- At `tpcc_scale: 1`, a warehouse has the specified size: 100,000 stock rows, plus 3,000 customers and 3,000 orders
  in each of its ten districts. This is about 500,000 rows. All warehouses share 100,000 items.
- `tpcc_scale` makes the tables smaller, so that a test loads in seconds. It is not a TPC-C scale.
- The table `tpcc_meta` records the seed and the size, and marks the load as complete. `run` refuses a database that
  was loaded with different values.

## Not a tpmC result

The workload has no keying time and no think time: a worker starts its next transaction when the last one ends.
`tpcc.json` reports New-Orders per minute, but this value is not a tpmC. It is not comparable with published TPC-C
results.

The specification has about one active terminal for each warehouse. Thus, set `workers` equal to `tpcc_warehouses`.
More workers than warehouses cause many conflicts on the warehouse row, which each Payment writes. For example, with 8
workers on 1 warehouse at serializable isolation, 74 Payments still had a conflict after 30 retries in a two-minute run.

## Transactions

- The three write transactions use the `isolation` and `locking` of the cluster.
- After a conflict, a transaction starts again from `BEGIN`, up to 30 times, with a random wait that increases.
- A conflict after all retries is a normal conflict. It fails a run without `expect_faults`.
- Order-Status and Stock-Level read the serializable read-only snapshot at each isolation level.

## Check

The run fails when:

1. **A consistency condition is false after the run.** The client reads each table and calculates the conditions (see
   the table below). It does this before the warm-up and after the drain. It refuses a database that breaks a
   condition before the run. Each transaction keeps the conditions true when it commits as one unit. Thus, a broken
   condition means that a commit applied in part, applied two times, or was read in part. This is never waived, also
   under `expect_faults`.
2. **A ledger band is broken (L1 to L3).** The conditions cannot see a commit that was acknowledged and then lost as a
   whole. Thus, the workload compares three counters with the answers that the client got. Each counter must increase
   by at least the acknowledged commits, and by at most those plus the indeterminate commits.
3. **A transaction saw a state that no order of whole transactions can make.** For example: an update of a row that
   it just read matched no row; an order has fewer lines than `o_ol_cnt`, or is delivered with lines not delivered; an
   order ID is given two times; or `w_ytd` differs from `SUM(d_ytd)` in a Stock-Level snapshot. These go to
   `tpcc-anomalies.jsonl`.
4. **A transaction type has no commit in the measured window.**

| Condition | Rule |
|---|---|
| C1 | `w_ytd` = `SUM(d_ytd)` of the warehouse |
| C2 | `d_next_o_id - 1` = `MAX(o_id)` = `MAX(no_o_id)` of the district |
| C3 | `MAX(no_o_id) - MIN(no_o_id) + 1` = `COUNT(new_order)` of the district |
| C4 | `SUM(o_ol_cnt)` = `COUNT(order_line)` of the district |
| C5 | `o_carrier_id` is null exactly when the order has a `new_order` row |
| C6 | `o_ol_cnt` = `COUNT(order_line)` of the order, and no line without its order |
| C7 | `ol_delivery_d` is null exactly when `o_carrier_id` is null |
| C8 | `w_ytd` = `SUM(h_amount)` of the warehouse |
| C9 | `d_ytd` = `SUM(h_amount)` of the district |
| C10 | `c_balance` = `SUM(ol_amount)` of the delivered lines - `SUM(h_amount)` of the customer |
| C12 | `c_balance + c_ytd_payment` = `SUM(ol_amount)` of the delivered lines of the customer |
| X1 | `c_payment_cnt` = `COUNT(history)` of the customer |
| X2 | `c_delivery_cnt` = the orders of the customer delivered since the load |
| X3 | `SUM(s_ytd)`, `SUM(s_order_cnt)`, `SUM(s_remote_cnt)` of the warehouse = the order lines that it supplied since the load |
| L1 | `d_next_o_id` increased by the acknowledged New-Order commits of the district |
| L2 | `w_ytd` increased by the acknowledged Payment amounts of the warehouse |
| L3 | The delivered orders of the warehouse increased by the acknowledged deliveries |

C1 to C12 come from clause 3.3.2. X1 to X3 are added conditions of the same type. Condition 11
(`COUNT(orders) - COUNT(new_order)` = 2,100 for each district) is true only until the first delivery, so the workload
does not check it.

Each check reads the tables of all warehouses. At four full-size warehouses, this is about two million rows.

## Results

In `artifacts/run/`:

| File | Contents |
|---|---|
| `tpcc.json` | For each transaction: runs, commits, planned rollbacks, conflicts after the retries, indeterminate commits, errors, retries, mean, p50, p95, p99, max. Also New-Orders per minute, and each condition with its count, its violations, and the first five cases. `scenario.json` includes it. |
| `tpcc-anomalies.jsonl` | Each anomaly. Only when there is one. |
| `reconciliation.json` | A `Tpcc` object. |

`summary.json` and `intervals.csv` have their usual format. All transactions count as writes.

## Differences from the specification

The missing think times are one difference. The others:

| Where | Difference |
|---|---|
| Schema | Keys and counters are `INT64`. Money is `NUMERIC`, because CamusDB refuses `DECIMAL(12,2)`. Dates are `INT64` milliseconds since the Unix epoch. `history` has a string primary key `h_id` that the client makes unique. No foreign keys. |
| All write transactions | Counters change with relative updates (`SET x = x + n`), and `s_quantity` with a `CASE` in the `UPDATE`. Thus, the conditions also stay true at read committed. |
| New-Order | `d_next_o_id` is increased first and then read, so the order ID belongs to the transaction. The warehouse is read before the district is written. Stock rows are taken in key order. The order lines go in as one multi-row `INSERT`. |
| Delivery | One database transaction for each district (clause 2.7.4.1 permits this), run at once, not queued. One transaction over the ten districts almost never commits at optimistic serializable: 2 commits and 957 retries in two minutes. If another delivery took a `new_order` row first, the transaction of the district starts again. |
| Stock-Level | `COUNT(*)` over a `SELECT DISTINCT` derived table, because CamusDB does not support `COUNT(DISTINCT)`. Qualified column names in the join. It also reads `w_ytd` and `SUM(d_ytd)` for the snapshot check. The district is random. |
| Terminals | A worker uses one warehouse, not one district. |
| `tpcc_scale` below 1 | The NURand constant A is the largest power of two minus one that is not more than a third of the range. At the specified ranges, the workload uses the specified values (255, 1023, 8191). |

## Examples

- `scenarios/tpcc-smoke.yml`: four warehouses at scale 0.1, serializable, two minutes.
- `scenarios/tpcc-smoke-rc.yml`: the same at read committed.
- `scenarios/tpcc-kill.yml`: kills and a network partition.
- `scenarios/tpcc-w4-solarium.yml`: four full-size warehouses on SolariumDb, ten minutes.
