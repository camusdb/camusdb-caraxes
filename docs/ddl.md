# Transactional DDL workload

[Back to the README](../README.md). Terms: [glossary](glossary.md).

CamusDB can run schema changes (DDL) inside a transaction. The `ddl:` block tests this feature. It runs many clients
that change the schema in transactions, records each operation in a history, and checks the history against the rules
of CamusDB transactional DDL. The CamusDB documents that define these rules are
`docs/transactions-locking-and-isolation.md` §9.7 and `docs/distributed-schema-architecture.md` §9.2.

The `ddl:` block runs on the host, beside the main workload. The main workload keeps writes on the shared tables. With
`kind: bank`, its balance checks also apply. The DDL clients run on the host for two reasons:

- The REST routes accept DDL in a transaction. The gRPC transaction session does not.
- One process gives one clock to all clients. The real-time checks need this. The clock starts with the nemesis, so
  the history and `timeline.jsonl` agree.

```yaml
cluster:
  camusdb: { transactional_ddl_enabled: true }
ddl:
  migrators: 6
  templates: { chain_view: 25, swap: 15, rename: 10, create_fill: 15, drop_rollback: 10, shared_index: 5 }
  require: { commits_per_template: 5, in_window_observations: 20 }
nemesis:
  events:
    - { at: 40s, fault: kill-ddl-txn, target: camus1 }
```

## Clients

| Client | Key | What it does |
|---|---|---|
| Migrators | `migrators` | Each runs one template at a time, in an explicit transaction on a random node. It ends with COMMIT, ROLLBACK (`rollback_percent`), or nothing (`abandon_percent`). An abandoned transaction keeps the DDL lock until a kill or the end of the run. |
| Observers | `observers_per_node` | Each stays on one node and reads the objects of the templates. Each read is one statement, so it sees one schema and one snapshot. |
| Writers | `writers` | Write rows that a staged constraint must refuse, and valid rows that nothing may refuse. |
| Autocommit | `autocommit` | Create and drop tables, and build an index, outside transactions. These statements share the DDL lock. |

Retries:

- A migration refused with `CADB0502` or `CADB0504` runs again from BEGIN, as a new migration with a new ID, up to
  `retries` times.
- A COMMIT that answers `CADB0509` is sent again on the same transaction.
- A COMMIT with no answer makes the migration `unknown`. The reads after the run decide its result, as Jepsen does for
  operations with an unknown result.

## Templates

`templates:` gives a weight to each template. Each object and row that a migration makes has the migration ID in it.

| Template | What the transaction does | What a read must never see |
|---|---|---|
| `chain_view` | Adds a comment to the rows table of the chain (this takes the lock), reads the list of a view, replaces the view with the list plus its ID, and inserts a row with its ID. | Two commits that read the same list (a lost schema update), or a list next to a different number of rows. |
| `chain_cols` | Reads the columns of a table (this fixes its layout), then adds a column named for its ID. | The same as `chain_view`, through the check of the first schema statement. |
| `chain_view_unlocked` | `chain_view` with the read before the first schema statement. | Reported as the `view-pin` finding: schema pins cover tables, not views. |
| `swap` | Fills a new table, drops the live table, and renames the new table to the live name. | The live name missing, two versions, or part of a version. |
| `rename` | Renames `a` to `mid` to `b`, with its column and a pointer row. | The middle name, a name with the column of another name, or a pointer that does not agree. |
| `create_fill` | Creates a table, its rows, an index, a filled column, and a CHECK. A later migration drops it. | A table without all of its parts. |
| `drop_rollback` | Drops a table (after an update of its rows), an index, or a column, and rolls back. Or drops and creates it again with the same contents, and commits. | A missing row, index entry, or column. |
| `shared_index` | Runs `CREATE INDEX` on `shared_table` (default `workload_accounts`) over `shared_column` (default `balance`, a NOT NULL `INT64`), as an online build, and commits or rolls back. Or drops the index. | The index readable before COMMIT, an index with a missing or extra entry, or the index after ROLLBACK. |
| `shared_constraint` | Stages a CHECK, NOT NULL, or FOREIGN KEY on the table of the writers. Or drops it. | A row accepted while the constraint was active, or refused while it was not. |
| `objects` | Creates, replaces, and drops sequences, views, inline functions, and triggers (`object_kinds`). | A version that never committed, or that a later version replaced. |

## Violations

The checker treats each slot as a register. The versions of the register are the migrations that write it, in the
order of their COMMITs. A violation fails the run:

| Violation | Meaning |
|---|---|
| `dirty-read` | A read saw a version of a migration that never committed. |
| `early-read` | A read saw a version whose COMMIT was not sent before the read ended. |
| `stale-read` | A read saw an older version after the COMMIT of a newer version returned. When COMMIT returns, each live node has the change. |
| `impossible-read` | A read saw a value that no version had. |
| `fractured-read` | A read saw part of a migration without the rest. |
| `non-monotonic` | A read saw an older state than a read that ended before it started, through a table that each migration of the slot changes. |
| `lost-schema-update`, `non-serial-schema`, `chain-divergence` | A chain is not one serial history, or a commit is missing from it. |
| `ddl-lock-overlap` | Two committed DDL transactions of one database held the DDL lock at the same time. A transaction whose only change is a staged CHECK or NOT NULL is not counted. |
| `constraint-window` | A row was accepted while a staged constraint was certainly active, or refused by a constraint that was certainly absent. |
| `kill` | A transaction that `KILL TRANSACTION` ended committed. |
| `flip`, `branch`, `end-state`, `stall` | See [Setting flips, branches, and stalls](#setting-flips-branches-and-stalls) and [End state](#end-state). |

## Findings

A finding fails the run only when `fail_on` names its class:

| Finding | Meaning |
|---|---|
| `non-monotonic-unfenced` | The same as `non-monotonic`, but through a new name, a view, a sequence, or a function. CamusDB does not protect these: a node resolves a new name without a wait for a pending change. Between the publish on the first node and the return of COMMIT, one node can show a new table and another node not. |
| `view-pin` | The anomalies of `chain_view_unlocked`. |
| `unexpected-refusal` | A migration refused with a code that the templates do not expect. |
| `autocommit` | An autocommit statement refused with such a code. |

## End state

After the workload, on the cluster with no load:

1. The driver waits until no transaction holds the DDL lock (`SHOW CLUSTER TRANSACTIONS`).
2. It reads each slot of the run on each node until two reads `stable_seconds` apart agree.
3. Each node must accept a schema change.
4. Each node must show the last committed version of each slot (`end-state`).

## Setting flips, branches, and stalls

- **Setting flips** (`setting_flips: [{ at, hold, outcome }]`) pause the migrators and the autocommit client, then
  turn `transactional_ddl_enabled` off and on again. A transaction that changed the schema before the flip keeps its
  rules: its tables stay invisible until it ends, and then they are whole or absent on each node. It ends before the
  next transaction starts. A transaction that starts with the setting off commits each schema statement at once (its
  table stays after its ROLLBACK). That would change the schema under the first transaction, and CamusDB would refuse
  its COMMIT with `CADB0502`. A transaction that starts after the setting is on again must roll back its schema
  statement (`flip`).
- **Branches** (`branch_every`): at this interval, the driver makes a branch of the database while migrations commit,
  reads each slot in it, and drops it. A branch is one moment of its source, so it must hold whole versions only
  (`branch`).
- **Stalls** (`max_stall_seconds`): the run fails when no DDL transaction committed for a longer time while the
  migrators ran (`stall`). The verdict always reports the longest stall.

The verdict also reports the longest wait of a first schema statement for the DDL lock. It also reports the number of
waits in which a later transaction got the lock and committed first. With `kill-ddl-txn`, it reports the time from each
kill to the next commit.

## Coverage (`require:`)

A run below one of these numbers fails as VACUOUS:

| Key | Counts |
|---|---|
| `commits_per_template` | Committed migrations of each template. |
| `base_moved` | Migrations refused with `CADB0502`. |
| `in_window_observations` | Reads made while a migration of their slot committed. |
| `unknown_commits` | COMMITs with no answer. |
| `resolver_lines` | Node log lines in which the resolver ends a change set that its transaction left pending. |
| `kills` | Transactions killed while they held the lock (an ok answer or `CADB0568`). The verdict also reports the KILLs that came after their holder ended. |

## Faults

| Fault | What it does |
|---|---|
| `kill-ddl-txn` | Finds a transaction that holds the DDL lock of the workload database, preferably on another node. It sends `KILL TRANSACTION` from its target. It waits up to `kill_wait_seconds` (default 20) for such a transaction. If the holder ended before the KILL reached it (`CADB0501`: it committed, or a finalize owned it; `CADB0566`: it is no longer open), the fault records a miss and kills the next holder, within the same `kill_wait_seconds`. `CADB0568` counts as a kill: the KILL fenced the transaction, and only its rollback had not ended yet. |
| `pause-ddl-stager` | Freezes (SIGSTOP) the node of a migration that staged a constraint on a shared table and did not send COMMIT yet. It waits up to `kill_wait_seconds` (default 20) for such a migration, and freezes nothing if none appears. Its target names no node. The heal unfreezes the node. |

Settings for `shared_constraint`:

- `constraint_kinds`: any of `ck`, `nn`, and `fk`. Default: all three. It limits the constraints that the template
  stages and that the writers break.
- `stage_hold_ms`: keeps the transaction open for this time after its staged constraint answered.

A staged constraint must refuse bad rows from its statement until its transaction ends. There is one exception: if the
lock of the transaction expired, the constraint holds only until another transaction takes the lock with its first
schema statement.

## Results

- The history: `ddl-history.jsonl` in the run directory.
- The findings: `artifacts/run/ddl-verify.json`.
- To check a history again without a cluster: `caraxes check-ddl --scenario <yml> --run <run dir>`.

Examples:

- `scenarios/ddl-preflight.yml`: no faults.
- `ddl-contended.yml`, `ddl-kill.yml`, `ddl-kill-txn.yml`, `ddl-partition.yml`.
- `ddl-pause-lease.yml`: pauses longer than the lease of the DDL lock.
- `ddl-objects-flip-branch.yml`: objects, setting flips, and branches.
- `ddl-pause-stager.yml`: freezes during a staged NOT NULL.
- `ddl-dml-faults.yml`: TPC-C (INSERT, UPDATE, and DELETE) instead of bank, `shared_index` on `new_order`, and kills,
  partitions, a pause, and `kill-ddl-txn` in one run.
