# TPC-H workload (`tpch`)

[Back to the README](../README.md). Terms: [glossary](glossary.md).

TPC-H is a standard benchmark of analytical queries. `kind: tpch` runs its 22 queries over its 8 tables. The workload
is read-only. It measures the latency of each query and checks each answer.

```yaml
workload:
  kind: tpch
  tpch_scale: 0.1          # 1 is about 8.66 million rows; default 0.01; minimum 0.01
  tpch_queries: 1-16,18,22 # optional; empty runs all 22
  mode: closed             # required: workers = concurrent query streams
  workers: 4
  read_percent: 100        # required
  write_percent: 0
  duration: 10m
```

The workload is derived from TPC-H. It is not an official TPC-H run, and its results are not comparable with published
TPC-H results.

## Data

`init` loads the tables from a seeded generator in `CamusDB.Workload`. The generator follows the row counts, keys, and
value distributions of the specification, but it is not the official `dbgen` tool.

- CamusDB has no bulk import. The rows go in as multi-row `INSERT` statements over `tpch_load_connections`
  connections (default 8).
- The table `tpch_meta` records the row count of each table and the exact answers of Q1 and Q6. Its row also marks
  the load as complete.

## Check

The data does not change after the load, so each query has one correct answer.

1. Before the warm-up, the workload runs each query once on the cluster with no load. This is the *reference pass*.
2. It compares the table counts and the Q1 and Q6 answers with the values in `tpch_meta`. It keeps the answers.
3. It compares each later run of a query with its reference answer. Integers, strings, and NUMERIC values must be
   exactly equal. float64 values must agree within a relative 1e-9. The rows are compared as a multiset.

The run fails when:

- A query returns different rows, at any time. This is never waived, also under `expect_faults`.
- A query has no verified run in the measured window. Give slow queries a longer `duration`, or remove them.

A query that a fault cuts counts as an error. All workers take queries in turn from one shared list, so the run reaches
each query. With a nemesis, schedule the first fault after the load and the reference pass.

The default request timeout of 10 s is too short for most queries. This workload uses 600 s, unless
`request_timeout` is set.

## Results

In `artifacts/run/`:

| File | Contents |
|---|---|
| `tpch.json` | For each query: runs, errors, mismatches, mean, p50, p95, p99, max, and queries per hour. `scenario.json` includes it. |
| `tpch-reference.json` | The rows, digest, and time of each reference answer. |
| `tpch-mismatches.jsonl` | Each wrong answer. Only when there is one. |
| `reconciliation.json` | A `Tpch` object. |

`summary.json` and `intervals.csv` have their usual format. All queries count as reads.

## Changes to the query text

CamusDB SQL needs these changes:

| Query | Change |
|---|---|
| all | Fixed parameters. Date arithmetic is calculated in advance as date literals, because the grammar has no `interval '90' day (3)`. |
| all | Decimal constants are `NUMERIC '...'` literals. A bare decimal literal is a float64: in Q6, `0.06 + 0.01` would exclude a discount of exactly 0.07. |
| Q15 | A common table expression, not `CREATE VIEW`. |
| Q16 | `COUNT(*)` over a `SELECT DISTINCT` derived table, because CamusDB does not support `COUNT(DISTINCT)`. |
| Q19 | The join and the conditions that the three branches share are written one time, outside the `OR`. |
| Q22 | `substring(c_phone, 1, 2)`. |
| Q2, Q3, Q10, Q18, Q21 | A key is added to `ORDER BY`, so that `LIMIT` always cuts at the same row. |

Schema changes:

- Money and quantity columns are `NUMERIC`, because CamusDB refuses `DECIMAL(15,2)`. Keys are `INT64`.
- There are no foreign keys.
- Secondary indexes: `lineitem (l_partkey, l_suppkey)`, `orders (o_custkey)`, and `partsupp (ps_suppkey)`.

Not included: the refresh functions RF1 and RF2, and random query parameters.

Examples: `scenarios/tpch-smoke.yml` and `scenarios/tpch-sf01-*.yml`.
