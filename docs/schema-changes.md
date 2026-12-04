# Schema changes under load

[Back to the README](../README.md). Terms: [glossary](glossary.md). Schedules and targets: [Faults](faults.md).

Two faults change the schema while the workload runs:

- `sql` runs one SQL statement, for example `CREATE INDEX`. The `schema_verify` block checks the result.
- `migrate` runs a group of schema changes in one transaction. A built-in check verifies the result.

For many concurrent schema transactions with a history checker, see [Transactional DDL](ddl.md).

## The `sql` fault

The fault runs one statement on its target node:

- An online schema change: `CREATE INDEX`, `ALTER TABLE ... ADD COLUMN`, `ADD CONSTRAINT ... FOREIGN KEY`, or
  `DROP INDEX`.
- A bulk write: `INSERT ... SELECT`, or a large `DELETE`.

You can put a kill, a network partition, or a pause inside its window. The window starts with the request and ends
`duration` after the answer. A schema change answers only after it fills the new index or column, so the window
includes that work.

Caraxes sends the statement from the host to the REST port of the node. A follower sends a schema change to the schema
leader. Thus, if you send each statement to a different node, you also test this forwarding. Two `sql` events on one
node must not overlap.

| Key | Default | Meaning |
|---|---|---|
| `sql` | (required) | The statement. |
| `expect` | `ok` | `ok`: the statement must succeed. `error`: it must fail. `any`: a fault can cut it, and `schema_verify` checks the result. |
| `sql_retries` | `10` | Retries after a refusal with a retryable code (`CADB0502`, `CADB0504`). |
| `sql_timeout_seconds` | `1800` | The timeout of the request. |

A statement whose result does not agree with `expect` fails the run. The timeline and the verdict record the number of
attempts.

## The `schema_verify` check

`schema_verify` runs after the workload, on the live cluster with no load:

| Part | Check |
|---|---|
| Convergence | Each node must report each listed element in the same state for `stable_seconds`. Then each element must agree with its `expect`: `present`, `absent`, or `either`. |
| `indexes` | A read through the primary key and a read through the index (`@{FORCE_INDEX=...}`) must return the same rows and values. Then `probe_rows` rows are looked up through the index at their current key, to find old entries. A `unique` index must have unique keys. |
| `columns` | Each row must hold `value`. With `not_null` (default `true`), no row is NULL. With `distinct: true`, no value occurs two times. |
| `foreign_keys` | `SHOW CREATE TABLE` must show the constraint, and no child row may point to a missing parent row. |
| `assertions` | A query that runs on each node. Its first value must equal `equals`. |
| `max_workload_errors` | The maximum number of non-retryable workload errors. Default 0; -1 turns it off. An online change must cost the application retryable conflicts only. |
| Node logs | A line `Abandoning coordinator job` fails the run. With `require_resume: true`, the run fails as VACUOUS if no node logged `Resuming coordinator job`, because then the faults missed the change. |

The findings go to the verdict and to `schema-verify.json`. With the `bank` workload, its balance checks also find
lost updates from a column fill.

```yaml
nemesis:
  events:
    - { at: 30s,  fault: sql,  target: camus2, expect: any, sql: "ALTER TABLE workload_accounts ADD COLUMN tier INT64 NOT NULL DEFAULT (7)" }
    - { at: 36s,  fault: kill, target: camus2, duration: 15s }    # the node that has the request
    - { at: 56s,  fault: kill, target: camus3, duration: 15s }    # kill each node in turn: one of them leads the schema partition
    - { at: 76s,  fault: kill, target: camus1, duration: 15s }
    - { at: 130s, fault: sql,  target: camus1, expect: any, sql: "ALTER TABLE workload_accounts ADD COLUMN tier INT64 NOT NULL DEFAULT (7)" }
schema_verify:
  require_resume: true
  indexes: [ { table: workload_accounts, name: acct_balance, columns: [balance], include: [version] } ]
  columns: [ { table: workload_accounts, name: tier, value: "7" } ]
  foreign_keys: [ { table: workload_holds, name: fk_holds_account, column: account_id, parent: workload_accounts } ]
  assertions: [ { sql: "SELECT COUNT(*) FROM workload_holds WHERE amount < 20", equals: "0" } ]
```

No HTTP endpoint names the schema leader. Thus, to kill the node that runs the change, the scenario kills each node in
turn, and `require_resume` shows that one kill hit it. The last event sends the statement again after the heals and
requires the column `present`. This shows that the cut change finished or rolled back cleanly.

Examples: `scenarios/schema-preflight.yml`, `schema-add-column-kill.yml`, `schema-index-kill.yml`.

## The `migrate` fault

The fault runs one schema migration in one explicit transaction on its target node. The migration contains:

1. An index on the workload table (an online build).
2. A new table with one row.
3. A new column, and a row that uses it.
4. COMMIT, or ROLLBACK with `rollback: true`.

| Key | Default | Meaning |
|---|---|---|
| `migration` | (required) | The number of the migration. Its objects have the number in their names, so each event needs a different number. |
| `rollback` | `false` | End with ROLLBACK, not COMMIT. |
| `sql_retries` | `10` | Retries from BEGIN after a refusal with a retryable code. |
| `sql_timeout_seconds` | `1800` | The timeout of each request. |

The nodes need `transactional_ddl_enabled`, through the `camusdb:` settings. A COMMIT that answers `CADB0509` is sent
again on the same transaction. A COMMIT with no answer stays as it is.

```yaml
cluster:
  camusdb: { transactional_ddl_enabled: true }
nemesis:
  events:
    - { at: 45s, fault: migrate, target: camus2, migration: 3, sql_timeout_seconds: 60 }
    - { at: 46s, fault: kill,    target: camus2, duration: 12s }    # the node that runs the transaction
```

After the workload, Caraxes checks each live node:

- Each migration is whole or absent: the table with its row, the column, the index with one entry for each row, and
  the row of the log table. All nodes must agree.
- A migration whose COMMIT succeeded must be whole. A migration that was refused or rolled back must be absent. A
  migration with no answer can be either.
- Each node must accept a new schema change. A change left pending, or a DDL lock left held, makes it refuse.
- A run in which no migration committed fails as VACUOUS.

The findings go to the verdict and to `migration-verify.json`. Example: `scenarios/schema-transaction-kill.yml`.
