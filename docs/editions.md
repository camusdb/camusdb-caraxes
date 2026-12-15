# Schema edition migrations

[Back to the README](../README.md). Terms: [glossary](glossary.md).

A scenario with an `editions:` block runs schema edition migrations (`BEGIN EDITION`, `COMPLETE EDITION`,
`ROLLBACK EDITION`, deadlines) beside the workload, while clients of the previous edition, of no edition and of the new
edition read and write the same rows. The `edition-phase` fault kills, freezes or cuts off a node inside one phase of a
migration. The run fails when an answer or a row does not fit the state of the editions, when a write is lost, or when a
migration cannot end.

Scenarios: `scenarios/editions-preflight.yml` (no faults), `scenarios/editions-faults.yml` (read committed) and
`scenarios/editions-faults-serializable.yml` (the same faults under serializable isolation, with another fault seed).

## Lanes

A lane is one database with one operator and a group of clients. A database has one live migration at a time, so lanes
give parallel migrations. The first lane uses the workload's database when `share_workload_database` is true: the
workload is then a client with no edition. After a deadline or a completion it gets `CADB0858` or `CADB0853`, and
`COMPLETE EDITION` without `FORCE` is refused for as long as the workload runs.

The lane has a table with `rows` seeded rows, a unique index, an index on a column whose type the migrations change, a
view, and a small side table.

## Migrations

The operator runs migrations one after another:

1. The edition block, in an explicit transaction on a random node. `changes` gives the chance of each change in percent:

   | Change | Statements |
   | --- | --- |
   | `column` | `ADD COLUMN … USING`, `DROP COLUMN … DOWN USING` |
   | `type` | `ALTER COLUMN … TYPE … USING … DOWN USING` between FLOAT64 and INT64; it always comes with `table` |
   | `note` | `RENAME COLUMN` |
   | `index` | `RENAME INDEX` |
   | `side` | `CREATE TABLE` and `DROP TABLE` |
   | `table` | `RENAME TO` |

2. A time with two live editions, from `active_min_ms` to `active_max_ms`.
3. The ending, drawn by the weights of `endings`:

   | Ending | What it does |
   | --- | --- |
   | `complete` | `COMPLETE EDITION … FORCE` while every group of clients runs. |
   | `complete_clean` | The clients move to the new edition for `quiet_ms`, then `COMPLETE EDITION` without `FORCE`. |
   | `rollback` | `ROLLBACK EDITION`. |
   | `deadline` | A deadline of `deadline_seconds`; every node must refuse the previous edition after it. Half of the time a new deadline opens the edition again. Then a completion or a rollback. |
   | `block_rollback` | The transaction of the block rolls back after its fills. |

A completion or a rollback that a fault stops is sent again, to a random node, until it answers. A `COMMIT` without an
answer is decided by what the nodes show, or by the next `BEGIN EDITION`.

A map given in the scenario replaces the default map; a name that it leaves out gets 0.

## What is checked

Every column of a row is a function of `w`, the id of the write that made that version of the row. One read of one row
therefore shows a wrong `USING` or `DOWN USING` value, half a fill, or a column of the other edition.

The driver keeps the states in which a lane can be at each time. A state opens when the statement that leads to it is
sent, and it closes when a statement that ends it answers. An answer is right when one of the states possible during the
request explains it.

| Class | Meaning |
| --- | --- |
| `wrong-edition` | No possible state explains that the request was accepted, or refused with this code. |
| `garbage` | A row has a value or a set of columns that its edition does not have. |
| `other-edition-view` | A view gave rows of the new edition to a request of the previous edition. |
| `commit-crossing` | A request that ran while a block committed was refused, or got rows of the new edition, although its names are right before and after the commit. |
| `expression-failure` | `CADB0857` for a request that gave a value the edition accepts. |
| `lost-update`, `lost-write`, `lost-increment` | An acknowledged write is not in the history of its row. |
| `dirty-read`, `stale-read` | A read returned a refused write, or a version that an acknowledged write had replaced. |
| `missing-row`, `duplicate-row`, `count-mismatch` | A scan or a count does not fit the rows. |
| `missed-row` | A write found no row, and the row had the wanted version before and after it. |
| `sum-mismatch` | The sum that transfers keep constant changed. |
| `index-mismatch` | One statement counts different numbers of rows and index entries. |
| `refused-but-committed` | A `COMMIT` was refused, and the edition is live. |
| `stuck` | No block, or no ending, in `stuck_seconds`. |
| `stall` | No acknowledged write in a lane for `max_stall_seconds` (0: not graded). |
| `end-state` | After the run: a node with another edition, a hidden name, a wrong object, or a migration that does not run without load. |

A refusal with an unexpected code is a finding: it is reported and does not fail the run. `tolerate` lists classes that
are reported and do not fail the run.

After the workload, each lane is read on every node, then a completion and a rollback with every change run without load,
each followed by the same reads.

## The `edition-phase` fault

```yaml
- { at: 80s, fault: edition-phase, phase: commit, action: kill, victim: runner, duration: 12s }
```

| Key | Values |
| --- | --- |
| `phase` | `fill`, `commit`, `active`, `complete`, `rollback` |
| `action` | `kill` (default), `pause`, `partition` |
| `victim` | `runner` (default): the node that runs the statement. `other`: a random other node. |
| `kill_wait_seconds` | How long the fault waits for a migration to reach the phase. Default 20. |

The fault waits from `at` on, and the operator wakes it immediately before it sends the statement. The report counts a
phase hit when the injection overlaps the statement. The target of the event has no effect.

## Settings of the nodes

```yaml
camusdb:
  transactional_ddl_enabled: true
  edition_min_deadline_ms: 1000
  edition_recent_use_ms: 3000
  edition_deadline_check_interval_ms: 1000
```

The scenario is refused when `edition_min_deadline_ms` does not allow `deadline_seconds`, or when `edition_recent_use_ms`
is not below `quiet_ms`, and the `deadline` or the `complete_clean` ending has a weight.

## Coverage

`require` sets the least numbers of completed migrations, rollbacks, phase hits, resumed endings, commits without an
answer, and reads of each group (`reads_per_group`). A run below one of them fails as vacuous. The migrations after the
workload do not count.

## Artifacts

- `editions-history.jsonl`: every write, state, block, ending, violation and fault meeting, on the driver's clock.
- `artifacts/run/editions-verify.json`: the counts, the latency of each operation by phase, and the violations.
