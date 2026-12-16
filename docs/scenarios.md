# Scenario files

[Back to the README](../README.md). Terms: [glossary](glossary.md).

A scenario is one YAML file that describes one test. Real examples: `scenarios/smoke-*.yml` and
`scenarios/kill-follower.yml`.

```yaml
name: kill-example
cluster:              # the nodes
  name: kill-example
  nodes: 3
workload:             # the SQL load
  rows: 20000
  duration: 60s
nemesis:              # the faults (optional)
  events:
    - { at: 20s, fault: kill, target: camus2, duration: 20s }
checks:               # the pass and fail rules (optional; all keys have defaults)
  max_recovery_seconds: 45
```

## Top-level keys

| Key | Meaning | Page |
|---|---|---|
| `name` | The scenario name. It is also the name of the run directory. | |
| `cluster` | The nodes. | [below](#cluster-block) |
| `workload` | The SQL load. | [Workloads](workloads.md) |
| `nemesis` | The faults. | [Faults](faults.md) |
| `checks` | The pass and fail rules. | [Checks](checks.md) |
| `elle` | The settings of the Elle checker. | [Elle](elle.md) |
| `backup_verify` | The restore check after a backup scenario. | [Backups](backups.md) |
| `schema_verify` | The schema check after a schema-change scenario. | [Schema changes](schema-changes.md) |
| `ddl` | A transactional DDL workload beside the main workload. | [Transactional DDL](ddl.md) |
| `editions` | Schema edition migrations, with clients of every edition, beside the main workload. | [Schema editions](editions.md) |
| `settle_seconds` | The wait after seeding, so that leadership can settle. | [Performance](performance.md) |
| `precondition_device_gb` | Disk ballast before the measured window. | [Performance](performance.md#steady-disk-regime) |
| `teardown` | `false` keeps the cluster up after the run. Default: `true`. | |
| `capture_node_logs` | Copy the node logs into the results. Default: `true`. Some checks need the logs. | [Checks](checks.md) |

## Cluster block

The `cluster:` block of a scenario uses the same keys as a separate cluster spec file. Only `name` is required.

| Key | Default | Meaning |
|---|---|---|
| `name` | (required) | The cluster name. |
| `nodes` | `3` | The number of nodes. The nodes are `camus1` to `camusN`. |
| `partitions` | `3` | The number of data partitions. |
| `replication_factor` | `3` | The number of copies of each partition. |
| `leader_balancer` | `true` | Turn on the leader balancer. |
| `placement_rebalancer` | `true` | Turn on the placement rebalancer. |
| `zones` | none | One failure-zone name for each node. A fault with `target: zone:<name>` uses it. |
| `locking` | `optimistic` | The default locking of CamusDB: `optimistic` or `pessimistic`. |
| `isolation` | `read_committed` | The default isolation level: `read_committed` or `serializable`. |
| `key_range_sharding` | `false` | Route keys by range, not by hash. See [Range splits](range-splits.md). |
| `distributed_query_execution` | `false` | Run parts of a query on many nodes. |
| `max_query_parallelism` | `1` | The maximum parallel parts of one query. |
| `subnet` | `10.101.0` | The first three numbers of the cluster's /24 network. |
| `camusdb_repo` | `~/camusdb` | The CamusDB checkout to build the image from. |
| `image` | `caraxes/camusdb:<name>` | The image tag to build and run. |
| `spare_certs` | `5` | Extra node names in the certificate, for nodes that the `add-node` fault adds. |
| `diagnostics` | `true` | Turn on the node metrics. [Performance evidence](performance.md) needs them. |
| `memory_limit_mb` | none | The memory limit of each node container. See [below](#memory). |
| `gc_heap_hard_limit_mb` | none | The .NET heap limit of each node. See [below](#memory). |
| `data_tmpfs_mb` | none | Put `/data` on a RAM file system of this size. See [below](#memory). |
| `clock_skew` | `false` | Needed for the `clock-skew` fault. See [Clock skew](clock-skew.md). |
| `backups` | `false` | Turn on the backup API. See [Backups](backups.md). |
| `kahuna` | none | Settings that Caraxes copies into the `kahuna:` section of the node configuration. |
| `camusdb` | none | Settings that Caraxes copies into the root of the node configuration. |

Caraxes writes the `kahuna` and `camusdb` settings without a check, so they must be valid CamusDB option names.
`Caraxes.Core/Cluster/ClusterSpec.cs` lists all keys.

## Memory

- `memory_limit_mb` without `gc_heap_hard_limit_mb`: the .NET heap gets 60% of the container memory. The storage engine
  uses the remaining memory for its caches and memtables.
- SolariumDb 0.1.3 keeps its cache in .NET memory. A node with this version needs an explicit `gc_heap_hard_limit_mb`,
  or it can stop with `OutOfMemoryException`. SolariumDb 0.1.4 and later do not need it.
- An explicit `gc_heap_hard_limit_mb` always wins.

`data_tmpfs_mb` puts the `/data` directory of each node on a tmpfs of that size. The `fill-disk` fault needs this
limit. Use it to test disk pressure, not durability: the data is lost when the node restarts. Linux counts tmpfs pages
as container memory, so set a larger `memory_limit_mb` for the process plus the data. Also set
`gc_heap_hard_limit_mb`, so that the larger limit does not also make the heap and the CamusDB caches larger. For
example, a 4096 MiB limit gives a heap of 2458 MiB.

## Crash dumps

Each node writes a .NET minidump to `/dumps` when it crashes. `/dumps` is a host directory:
`runs/clusters/<name>/dumps/camusN/`.

- It is a bind mount, so the dumps stay after the teardown removes the volumes.
- It is not under `/data`, because a tmpfs `/data` disappears with the container.
- The file name has the process ID and the time, so a crash loop keeps each dump.
