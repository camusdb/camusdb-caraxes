# Backups

[Back to the README](../README.md). Terms: [glossary](glossary.md). Schedules and targets: [Faults](faults.md).

These features test the backup and point-in-time recovery (PITR) of CamusDB under load:

- The `backup` fault takes a backup while the workload runs.
- The `backup_verify` block restores the backups after the run and compares the data.
- The `add-node` fault replaces a lost node with a new node that starts from a backup.

## Cluster setting

`cluster.backups: true` turns on the backup API on each node:

- Each node gets a host directory at `/backups`, under the run directory of the scenario. The backups stay after the
  containers stop.
- Caraxes sets `kahuna.backup_dir: /backups/catalog`, `kahuna.restore_root: /backups/restore`, and
  `kahuna.backup_cluster_id` (the cluster name).
- Set the PITR window, the base-snapshot interval, and the retention through the `kahuna:` settings.

The backups are on a different file system than `/data`. Thus, the base copy is a real copy and not a hard link, as in
a production backup to a separate volume.

## The `backup` fault

The fault takes one backup on the target node, as a scheduled backup job of an operator does. The fault checks show
the cost of the backup to the workload.

| `backup_kind` | Meaning |
|---|---|
| `incremental` (default) | Adds to the newest backup in the catalog of the node. If the catalog is empty, it takes a full backup. |
| `full` | A complete backup. |
| `coordinated` | A consistent backup of the whole cluster. Only the leader of the meta partition accepts it. The fault tries the other nodes if the target is not the leader. |

- The window starts with the request and ends `duration` after the answer, so keep `duration` short.
- The timeline records the ID, kind, parent, partitions, and time of each backup.
- If the engine changes an incremental backup into a full backup, the timeline records this in capital letters.
- Backups are local to a node, so a chain of backups stays on the node that took it.
- A failed request is a nemesis error with no window. `backup_verify` counts it.

## The `backup_verify` check

```yaml
cluster:
  backups: true
  kahuna: { pitr_window_seconds: 7200, base_snapshot_interval_seconds: 1800 }
nemesis:
  events:
    - { at: 3m,  fault: backup, target: camus1, duration: 5s }                    # empty catalog: a full backup
    - { at: 7m,  fault: backup, target: camus1, duration: 5s }                    # incremental
    - { at: 11m, fault: backup, target: camus1, duration: 5s, backup_kind: full }
backup_verify:
  node: camus1                   # default: the node that the schedule names most, else camus1
  final_incremental: true        # take one last incremental backup after the load stops
  restore: true                  # restore the chain on the node (POST /v1/restore)
  boot: true                     # start a new cluster from the restore; needs teardown: true and each node hosting each range
  require_unbroken_chain: true   # each backup of the run must still be in the chain
  restore_timeout_seconds: 3600  # the node stops a restore when the request ends early, so cover the whole replay
checks:
  min_throughput_under_fault_fraction: 0.8   # throughput in each backup window: at least 80% of the median before it
```

After the workload, `backup_verify` does these steps:

1. It takes one last incremental backup on the node.
2. It reads a *fingerprint* of the live data: the row count, `SUM(balance)`, `SUM(version)`, and `MAX(version)`.
3. It checks the chain that ends at the newest backup: a full backup at the start, each link readable, and no changed
   backup kind. With `require_unbroken_chain`, each backup of the run must be in the chain.
4. It restores the chain on the node.
5. After the teardown, it starts the same cluster again, with the data of each node copied from the restore.
6. It reads the fingerprint on each node and compares it with the live fingerprint.

The run passes when the fingerprints are equal on each node and the reconciliation of the run passes.

`SUM(balance)` alone is not sufficient: each transfer keeps the sum the same, so a restore that lost the last ten
minutes has the same sum. `SUM(version)` increases with each transfer, so it shows lost writes.

The findings go to the verdict and to `backup-verify.json`. A step that cannot run fails the run.

Examples:

- `scenarios/bank-backup-preflight.yml`: short. It shows that all the steps work.
- `scenarios/bank-backup-soak-nvme-rel1119pkc.yml`: incremental backups.
- `scenarios/bank-backup-soak-nvme-rel1119pkc-full.yml`: full backups. It sets `require_unbroken_chain: false`,
  because each chain has one link only.

## The `add-node` fault

This fault does the recovery of an operator after the loss of a node:

1. A `kill` with `heal: false`, or a `remove-node`, removes a node for good. The cluster removes a dead member after
   5 s of suspicion plus 30 s of grace (the defaults).
2. A later `add-node` starts a new node that joins the remaining nodes with the CamusDB option `--join-existing`.

```yaml
nemesis:
  events:
    - { at: 20s,  fault: backup,   target: camus1, duration: 5s }
    - { at: 40s,  fault: kill,     target: camus3, heal: false }
    - { at: 100s, fault: add-node, target: camus1, duration: 5s, seed_from_backup: true }  # starts camus4
```

With `seed_from_backup: true` (the default), the fault starts the new node from a backup of the target node:

1. It takes an incremental backup on the target node.
2. It restores the chain on the target node.
3. It copies the restored data and the links of the chain to the new node.
4. It starts the new node with `--pitr-bootstrap-from` and the name of the last backup. The node replays the chain
   before Raft starts. The leader then sends only the changes after the backup.

Step 3 copies only the links of this chain, not the full catalog of the target node. The result of the injection tells
if the new node used the backup: its log must have the line `Seeded the node` and no line `presence frontier 0`. With
`seed_from_backup: false`, the new node starts empty and gets its data as a Raft snapshot.

Other facts:

- The new node gets the next free name (`camusN`). `node_name` chooses a name. The name must be in the certificate
  (`spare_certs` in [Scenario files](scenarios.md#cluster-block)).
- The new node uses the same image, configuration, environment, and mounts as the other nodes. The teardown removes it.
- The injection ends when the node is ready. CamusDB reports ready only after the node is a voter.

After the workload, `backup_verify` checks each new node: it must be a voter, ready, host the partitions of the
cluster, and read the same fingerprint as the live data. Example: `scenarios/bank-backup-replace-node-preflight.yml`.
