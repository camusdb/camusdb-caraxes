# Faults (nemesis)

[Back to the README](../README.md). Terms: [glossary](glossary.md).

The `nemesis:` block of a scenario injects faults while the workload runs. Caraxes records each injection and each
heal in `timeline.jsonl`, with the time from the start of the workload. The [checks](checks.md#fault-recovery) use this
file to find the cost of each fault.

## Schedules

There are two types of schedule.

A list of events:

```yaml
nemesis:
  seed: 7                    # seed for target: random
  events:
    - { at: 20s, fault: kill, target: random, duration: 20s }
    - { at: 60s, fault: slow, target: camus2, duration: 15s, delay_ms: 200 }
```

A random soak, which injects random faults until the workload ends:

```yaml
nemesis:
  seed: 42
  random:
    faults: [kill, pause, partition, slow]
    min_interval: 10s        # time between two faults: a random value from min_interval to max_interval
    max_interval: 18s
    duration: 12s            # how long each fault stays
    count: 0                 # maximum number of faults; 0 = no limit
```

Event keys:

| Key | Default | Meaning |
|---|---|---|
| `at` | `0s` | The time of the injection, from the start of the workload. |
| `fault` | (required) | The fault kind. See the table below. |
| `target` | `random` | The node or nodes. See [Targets](#targets). |
| `duration` | `10s` | The time from the injection to the heal. |
| `heal` | `true` | `false`: never heal. For example, a `kill` with `heal: false` removes a node for good. |

When the workload ends, Caraxes heals each fault that is still active. The cluster is never left broken.

Examples: `scenarios/kill-follower.yml`, `scenarios/partition-and-slow.yml`, `scenarios/soak-random.yml`.

## Targets

| Target | Meaning |
|---|---|
| `camus2` | One node, by name. |
| `random` | A random node. The `seed` makes the choice the same in each run. |
| `zone:<name>` | Each node of a failure zone (see `zones` in [Scenario files](scenarios.md#cluster-block)). For example, a `kill` of a zone kills all its nodes at the same time. |
| `leader` | The node that leads the most partitions when the event starts. |

For `target: leader`, Caraxes reads the `LeaderLocal` flag that each node reports in its placement. If no node leads a
partition at that moment (for example, during an election), Caraxes tries again each 0.5 s for up to 10 s. Then it
skips the fault. The timeline records the number of tries.

## Fault kinds

| Fault | What it does | Heal | Page |
|---|---|---|---|
| `kill` | Stops the node process with SIGKILL. | Restarts the node. | |
| `stop` | Stops the node with `docker stop` (SIGTERM, then SIGKILL after a grace period). | Starts the node. | |
| `pause` | Freezes the node process with SIGSTOP (`docker pause`). | Unfreezes it. | |
| `partition` | Cuts the node off from all its peers with iptables rules. | Removes the rules. | |
| `slow` | Adds network delay with tc netem. `delay_ms`, default 100. | Removes the delay. | |
| `loss` | Drops network packets with tc netem. `loss_percent`, default 10. | Removes the loss. | |
| `leader-transfer` | Asks the node to give the leadership of each partition that it leads to another voter. `to` names the new leader. The node must lead at least one partition. | No action. The window ends after `duration`. | |
| `remove-node` | Removes the node from the cluster through `/v1/cluster/leave`. | None: the change is permanent. | |
| `fill-disk` | Fills `/data` until the disk is full. | Frees the space. | [Disk faults](disk-faults.md) |
| `slow-disk` | Limits the disk writes of the node. | Removes the limit. | [Disk faults](disk-faults.md) |
| `disk-corrupt` | Kills the node and damages one data file. | Restarts the node. | [Disk faults](disk-faults.md) |
| `clock-skew` | Moves the wall clock of the node. | Moves it back. | [Clock skew](clock-skew.md) |
| `split` | Splits a range of the workload table at once. | No action. | [Range splits](range-splits.md) |
| `backup` | Takes an online backup on the node. | No action. | [Backups](backups.md) |
| `add-node` | Starts a new node that joins the cluster, with data from a backup. | None. | [Backups](backups.md) |
| `sql` | Runs one SQL statement, for example a schema change. | No action. | [Schema changes](schema-changes.md) |
| `migrate` | Runs a schema migration in one transaction. | No action. | [Schema changes](schema-changes.md) |
| `kill-ddl-txn` | Kills a transaction that holds the DDL lock. | No action. | [Transactional DDL](ddl.md) |
| `pause-ddl-stager` | Freezes the node of a migration that is about to commit a constraint. | Unfreezes it. | [Transactional DDL](ddl.md) |
| `edition-phase` | Kills, freezes or cuts off a node while an edition migration is in a named phase. | Undoes the action. | [Schema editions](editions.md) |

The `leader-transfer`, `split`, `backup`, and `remove-node` faults call CamusDB endpoints that accept only local
requests when authentication is off. Caraxes sends these requests from inside the network namespace of the node
container.
