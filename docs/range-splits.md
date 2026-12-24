# Range splits

[Back to the README](../README.md). Terms: [glossary](glossary.md).

With key-range sharding, CamusDB stores each key space in ranges. It splits a range into two when the range has too
many keys or too much load. The new range can then move to another partition. A split is a complex operation, so it is
an important test target.

There are two ways to get a split in a test:

- **Automatic split:** set the split thresholds and send enough load. See [below](#automatic-split).
- **Forced split:** the `split` fault splits a range at a chosen time. See [below](#the-split-fault).

## Automatic split

A range splits only when it has enough keys, or when its partition has too much load. A single-table workload puts all
its rows in one key space. Use the `fanout` workload (see [Workloads](workloads.md#fanout)) to put load on many key
spaces.

```yaml
cluster:
  key_range_sharding: true   # a hash-routed key space has no ranges to split
  partitions: 4              # the new range needs a partition to move to (minimum 2)
  leader_balancer: true      # moves the leadership of the new range off the busy node
  kahuna:
    range_split_threshold: 2000       # split a range when it has this many keys
    range_split_min_range_size: 250   # range_split_threshold must be at least 2 times this value
    range_split_load_threshold: 200   # split a partition that has this many log operations per second for some time
    enable_load_reports: true
```

Both thresholds are off unless you set them.

> **Warning:** A node with a wrong split configuration logs one warning for each cause, and then **starts**. Thus, a
> wrong configuration looks like a correct one. Before you report a split run as a pass, make sure that
> `SHOW ENGINE STATS` reports a `kahuna.range.splits` value above zero. Better: use `require_split` (below).

Examples:

- `scenarios/split-preflight.yml`: short, with no faults. It shows that splits occur.
- `scenarios/split-optimistic-45m.yml`: a 45-minute `fanout` soak.
- `scenarios/bank-optimistic-split-45m.yml`: the `bank` soak with only the split settings changed, for a comparison
  with the other `bank` runs.

The CamusDB document `docs/key-range-sharding.md` describes the database side.

## The `split` fault

The time of an automatic split depends on the load, so a scenario cannot put it inside the window of another fault.
The `split` fault can. It splits one key space of the workload table at its median key, through the CamusDB endpoint
`POST /v1/cluster/split-range`. The split goes through the same steps as an automatic split.

| Key | Default | Meaning |
|---|---|---|
| `split_table` | `workload_accounts` | The table to split, in the database of the workload. |
| `split_index` | none | An index name, to split the key space of that index. Without it, the fault splits the rows of the table. |
| `split_timeout_seconds` | `60` | The maximum time for the requests of one event. |
| `split_retries` | `60` | The maximum number of requests of one event, for all nodes together. |
| `split_required` | `true` | If `false`, a split that does not commit is only a note in the verdict. |

```yaml
nemesis:
  events:
    - { at: 70s, fault: kill,  target: camus1, duration: 20s }
    - { at: 76s, fault: split, target: camus3, duration: 10s }   # the split occurs while camus1 is down
```

Only the node that leads the partition of the range map can do a split. Thus, the fault sends the request to the
target node first. If that node is not the leader, the fault tries the other nodes, and follows the leader hint of an
answer when it has one. The rules for retries:

- A node that does not answer: the fault tries the next node.
- `NotLeader` answer: the fault tries the named leader. It asks a node again only after 0.5 s, so that an election does
  not use up all the retries.
- An error answer (for example HTTP 500) from the leader that the last `NotLeader` answer named: the fault asks the
  same node again, because no other node can do the split.
- A refusal that can clear with time (the ranges are not ready, the pause of writes did not confirm, a write in the
  range is not settled, the copy failed, the median scan did not complete): the fault asks again each 0.5 s, until the
  timeout or the retry limit.
- An answer with no clear result: the next answer shows the number of ranges, and the fault uses it to decide.

The heal does nothing; the window ends after `duration`. The timeline and the verdict record each result.

> **The run fails when a scheduled split does not commit.** The scenario claims a split in the window. If no split
> occurred, the run did not test the claim.

With `split_required: false`, the run does not fail for that split. Use it when the scenario needs some split of its
table, but not that one, and set `checks.require_split` to make sure that one occurred. Under pessimistic locking, one
key space can refuse the split for the full timeout: the split needs a lock on the upper half of the range, and a write
in progress there refuses it. `scenarios/append-split.yml` is an example.

A failed result names the last request, and keeps the error of an earlier request. Example:
`scenarios/bank-split-kill-window.yml`.

## Checks that a split or move occurred

A run can pass with no split at all. For example, a 3-node cluster with replication factor 3 has each range on each
node, so it never moves a copy. These checks fail such a run as VACUOUS:

```yaml
checks:
  require_split: true          # a range of a table of the workload must split during the workload
  require_replica_move: true   # the placement generation of a partition must increase during the workload
```

For `require_split`, the harness reads `SHOW RANGES` for the tables of the workload and for each of their indexes, on
each node, every 10 s and one more time when the workload ends. A range boundary that the first sample did not have is
a split. The verdict shows the count for each table and index:

```
split evidence over 14 range sample(s): elle_append split 3 time(s) (elle_append 2, elle_append@~pk 1)
```

- A split during the seeding (`init`) does not count.
- A split of a different table does not count. For example, `append` seeds `workload_accounts` but works only on
  `elle_append`. A new partition in the placement does not show which table split, so it is not sufficient.
- If no node gave a full answer for a table two times, the table is "not watched", and the check fails.

The tables come from `workload.kind`. If something other than the workload makes the table that splits, name the table:

```yaml
checks:
  require_split: true
  split_tables: [repro_marks]
```

Use these checks in each scenario whose claim is "correct during splits" or "correct during copy moves". Examples, all in
the nightly: `scenarios/append-split.yml`, `bank-split.yml`, `append-placement.yml`, and `bank-placement.yml`.
