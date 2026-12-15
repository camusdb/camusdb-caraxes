# Caraxes

[![nightly-append](https://github.com/camusdb/camusdb-caraxes/actions/workflows/nightly-append.yml/badge.svg)](https://github.com/camusdb/camusdb-caraxes/actions/workflows/nightly-append.yml)

Caraxes is a test harness that looks for correctness defects in [CamusDB](../camusdb), a distributed SQL database. It
uses the method of [Jepsen](https://jepsen.io): run a real cluster, send it load, break it on purpose, and then check
that the database lost or corrupted no data.

A test run does these steps:

1. Start a cluster of CamusDB nodes in Docker containers.
2. Load a dataset and send SQL transactions to the cluster. This load is the *workload*.
3. Inject faults while the workload runs. For example: kill a node, cut the network, slow the disk, or move a clock.
4. Check the results and give a verdict: PASS or FAIL.

One YAML file, the *scenario*, describes all four steps. The standard test cluster has 3 nodes, replication factor 3
(each partition has a copy on each of the 3 nodes), and the leader balancer on.

The [glossary](docs/glossary.md) defines the terms that these documents use.

## Requirements

- .NET 10 SDK.
- Docker with `docker compose`.
- A checkout of the CamusDB source. The default path is `~/camusdb`. Caraxes builds the node image from its
  `docker/Dockerfile`.

## Quick start

```bash
# Run one complete scenario. The exit code is 0 for PASS and 1 for FAIL.
dotnet run --project Caraxes -- run --scenario scenarios/smoke-optimistic.yml
```

The results go to `runs/scenarios/smoke-optimistic/`. The verdict is in `scenario.json`. To start a cluster and keep
it up, see [Commands](docs/commands.md).

## Documentation

Basics:

| Page | Contents |
|---|---|
| [Glossary](docs/glossary.md) | The terms of Caraxes, CamusDB, transactions, and Linux. |
| [Commands](docs/commands.md) | The command-line commands, their options, and where the results go. |
| [Scenario files](docs/scenarios.md) | The structure of a scenario file and the `cluster:` block. |
| [Checks and verdict](docs/checks.md) | How Caraxes decides PASS or FAIL, and the `checks:` block. |

Faults:

| Page | Contents |
|---|---|
| [Faults](docs/faults.md) | The `nemesis:` block: schedules, targets, and the process and network faults. |
| [Disk faults](docs/disk-faults.md) | `fill-disk`, `slow-disk`, and `disk-corrupt`. |
| [Clock skew](docs/clock-skew.md) | `clock-skew`: move the wall clock of one node. |
| [Range splits](docs/range-splits.md) | Automatic range splits, the `split` fault, and the checks that a split occurred. |
| [Backups](docs/backups.md) | The `backup` and `add-node` faults, and the `backup_verify` restore check. |
| [Schema changes](docs/schema-changes.md) | The `sql` and `migrate` faults, and the `schema_verify` check. |

Workloads:

| Page | Contents |
|---|---|
| [Workloads](docs/workloads.md) | The workload kinds, the common keys, and the `bank`, `fanout`, and `tokens` workloads. |
| [Elle](docs/elle.md) | The `append`, `rw`, and `predicate` workloads, checked with the Elle history checker. |
| [Transactional DDL](docs/ddl.md) | The `ddl:` block: schema changes in transactions, and its checker. |
| [Schema editions](docs/editions.md) | The `editions:` block: edition migrations with clients of every edition, and the `edition-phase` fault. |
| [TPC-H](docs/tpch.md) | The `tpch` workload: 22 analytical queries with checked answers. |
| [TPC-C](docs/tpcc.md) | The `tpcc` workload: the TPC-C transaction mix with consistency checks. |

Measurement and sweeps:

| Page | Contents |
|---|---|
| [Performance evidence](docs/performance.md) | Node metrics, build facts, baselines, and the comparison of two runs. |
| [Matrix sweeps](docs/matrix.md) | Run many scenario variants from one file. |
| [Leader-balance test](docs/leader-balance.md) | A direct test of the Raft leader balancer. |

## Roadmap

1. Cluster orchestration: done.
2. Workload integration: done.
3. Fault injection and membership changes: done.
4. Invariant workloads, verdict engine, and scenario matrix: done.
5. Disk faults: `fill-disk`, `slow-disk`, and `disk-corrupt` are done. Corruption through device-mapper is not done.
6. Elle history checks: list-append, rw-register, and predicate workloads are done.

## Related test suites

Caraxes tests CamusDB from end to end. The layers under CamusDB have their own Jepsen suites:

- [Kahuna Jepsen](https://github.com/kahunakv/kahuna-jepsen): Kahuna is the distributed key-value and lock layer
  under CamusDB.
- [Kommander Jepsen](https://github.com/kahunakv/kommander-jepsen): Kommander is the Raft library under Kahuna.

## Blog

- [A Dragon to Attack Our Own Database](https://camusdb.github.io/blog/a-dragon-to-attack-our-own-database/): why
  Caraxes exists.
