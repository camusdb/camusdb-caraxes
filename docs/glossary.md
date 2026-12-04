# Glossary

This page defines the terms that the Caraxes documents use. [Back to the README](../README.md).

## Caraxes terms

| Term | Meaning |
|---|---|
| Scenario | A YAML file that describes one test: the cluster, the workload, the faults, and the checks. See [Scenario files](scenarios.md). |
| Cluster spec | The description of the nodes: the `cluster:` block of a scenario, or a separate YAML file for the `up`, `down`, `status`, and `logs` commands. |
| Workload | The SQL load that a scenario sends to the cluster. The `CamusDB.Workload` tool makes it. Its `init` step loads the dataset (*seeding*). Its `run` step sends the measured load. |
| Nemesis | The part of Caraxes that injects faults. The name comes from Jepsen. |
| Fault | One failure that the nemesis injects, for example a node kill. |
| Heal | The end of a fault, for example the restart of a killed node. |
| Fault window | The time from the injection of a fault to its heal. |
| Measured window | The part of the workload run that the results count. Seeding, warm-up, and drain are not in it. |
| Timeline | The file `timeline.jsonl`. It records each injection and heal, with its time from the start of the workload. |
| Verdict | The result of a run: PASS or FAIL, with notes. It is in `scenario.json`. |
| VACUOUS | A FAIL because the run did not test what it claims. For example, a split scenario in which no range split occurred. |
| Reconciliation | The check after the workload that compares the database contents with the answers the clients got. Its result is in `reconciliation.json`. |
| Arm | One scenario of a set of scenarios that differ in one setting, for a comparison. Many scenario files are arms. |
| Matrix, cell | A matrix file makes many scenarios from the product of its axes. Each of these scenarios is a cell. |
| Nightly | The GitHub Actions workflows in `.github/workflows/` that run scenarios each night or each week. |

## CamusDB terms

| Term | Meaning |
|---|---|
| CamusDB | The distributed SQL database under test. |
| Kahuna | The distributed key-value and lock layer under CamusDB. It stores the rows and runs the transactions. |
| Kommander | The Raft library under Kahuna. |
| Raft | A consensus protocol. A group of nodes elects one *leader*. The other nodes are *followers*. The leader writes each change to a log and copies it to the followers. A change commits when a majority of the group stores it. |
| Voter | A node that votes in Raft elections and counts for the majority. A new node becomes a voter after it catches up. |
| Partition | One Raft group and the data that it owns. A *network partition* is a different thing: see the `partition` fault in [Faults](faults.md). |
| Replication factor (RF) | The number of nodes that keep a copy of each partition. |
| Placement | Which nodes host each partition, and which node leads it. `GET /v1/cluster/placement` shows it. |
| Leader balancer | A CamusDB function that moves partition leadership so that each node leads a fair share. |
| Placement rebalancer | A CamusDB function that moves copies of partitions between nodes. |
| Key space | The keys of one table, or the keys of one secondary index. |
| Range | A contiguous part of a key space. With key-range sharding, each range belongs to one partition. |
| Split | The division of one range into two ranges. The new range can move to a different partition. |
| Storage engine | The local store of each node: RocksDB or SolariumDb. |
| WAL | Write-ahead log. A node writes each change to this log before it applies the change, so that it can recover after a crash. |
| Memtable, SST | A storage engine keeps new writes in memory (the memtable). It then writes them to sorted files on disk (SST files). |
| HLC | Hybrid logical clock. A CamusDB clock that combines the wall clock with a counter. It gives a timestamp to each transaction. |
| Intent | A write of a transaction that is not committed yet. It also locks the key. |
| One-phase commit | A commit that writes the data and the commit decision in one step. Kahuna calls the data of such a commit a *bundle*. |
| PITR | Point-in-time recovery: the restore of a database to a time in the past, from a chain of backups. |
| DDL | SQL statements that change the schema, for example `CREATE TABLE` or `CREATE INDEX`. |

## Transaction terms

| Term | Meaning |
|---|---|
| Transaction | A group of SQL statements that commits or aborts as one unit. |
| Isolation level | What a transaction can see of other transactions that run at the same time. CamusDB has `read_committed` and `serializable`. |
| Read committed | Each statement sees only committed data. Two statements of one transaction can see different data. |
| Serializable | The result is the same as the result of some order of the transactions, one after the other. |
| Strict serializable | Serializable, and the order also agrees with real time: a transaction that starts after another one ends comes after it. |
| Snapshot | A consistent view of the database at one time. A read-only transaction in CamusDB reads a snapshot. |
| Locking | `optimistic`: the database checks for conflicts at commit. `pessimistic`: the database locks rows when a transaction uses them. |
| Conflict | The database refuses a transaction because another transaction changed the same data. The client can try the transaction again. |
| Acknowledged | A commit for which the client got a success answer. The database must not lose it. |
| Indeterminate | A commit for which the client got no answer. Its writes can be in the database or not. Jepsen calls this result `info`. |

## Check terms

| Term | Meaning |
|---|---|
| Jepsen | A method and a tool set to test distributed databases under faults. |
| Elle | The Jepsen checker of transaction histories. It finds cycles in the dependencies between transactions. `elle-cli` is its command-line program. See [Elle](elle.md). |
| History | The record of each transaction attempt of a workload: the start (*invoke*) and the result (`ok`, `fail`, or `info`). |
| Invariant | A property that must be true in each committed state. For example: the sum of all account balances does not change. |
| Anomaly | A result that the isolation level does not permit. The table below gives the names that Elle uses. |

| Anomaly | Meaning |
|---|---|
| G0 | Dirty write: a cycle of transactions that each overwrite a write of the next. |
| G1a | Aborted read: a transaction reads a value that an aborted transaction wrote. |
| G1b | Intermediate read: a transaction reads a value that its writer later replaced in the same transaction. |
| G1c | A cycle of write and read dependencies between committed transactions. |
| G-single | Read skew: a transaction sees some of the writes of another transaction, but not all. |
| G2-item | Write skew on single keys: two transactions each read a key that the other one then writes. |
| G2 | The same as G2-item, but with predicate reads (reads of all rows that match a condition). |
| Lost update | Two transactions read the same value and both write a new value. One of the writes is lost. |
| Phantom | A predicate read of a transaction sees a row appear or disappear during the transaction. |

## Linux and Docker terms

| Term | Meaning |
|---|---|
| SIGKILL | A Linux signal that stops a process at once, with no cleanup. |
| SIGSTOP, SIGCONT | Linux signals that freeze a process and let it continue. |
| iptables | The Linux packet filter. Caraxes uses it to cut a node off the network. |
| tc netem | A Linux tool that adds network delay or packet loss. |
| cgroup | A Linux control group. It limits the CPU, memory, and disk I/O of a container. `io.max` is the cgroup v2 limit for disk I/O. |
| tmpfs | A file system in RAM. Its data is lost when the container stops. |
| ENOSPC | The Linux error "no space left on device". |
| Bind mount, named volume | Two ways to give a directory to a container. A bind mount is a directory of the host. A named volume is storage that Docker manages. |
| LD_PRELOAD | A Linux setting that loads a library into a process first, so that the library can replace system functions. |
| Minidump | A small file with the state of a process at a crash, for analysis after the crash. |

## Measurement terms

| Term | Meaning |
|---|---|
| ops/s | Operations per second. |
| p50, p95, p99 | Latency percentiles. For example, 99% of operations take less time than the p99 latency. |
| Open loop | The workload sends operations at a fixed rate (`target_ops`), whatever the latency of the answers. |
| Closed loop | Each worker sends its next operation when its last operation ends. The rate is the maximum that the cluster gives. |
| Coefficient of variation | The standard deviation divided by the mean. It shows the spread of repeated runs. |
