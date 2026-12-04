# Disk faults

[Back to the README](../README.md). Terms: [glossary](glossary.md). Schedules and targets: [Faults](faults.md).

| Fault | Tests | Needs |
|---|---|---|
| `fill-disk` | A full disk. | `data_tmpfs_mb` on the cluster. |
| `slow-disk` | A slow disk, or a disk that stops for some time. | A data volume, not tmpfs. |
| `disk-corrupt` | Damaged data files after a crash. | A data volume, not tmpfs. |

## `fill-disk`

The fault writes to `/data` of the node until the write fails with ENOSPC. The heal frees the space.

The fault needs a size limit on `/data`. Set `data_tmpfs_mb: <MiB>` on the cluster: `/data` then becomes a tmpfs of
that size. See [Memory](scenarios.md#memory) for the memory settings that tmpfs needs. Example: `scenarios/disk-full.yml`.

## `slow-disk`

The fault limits the disk I/O of one node with the cgroup v2 `io.max` setting. Each durable write of the node then
waits: WAL writes, SST writes, and their fsync calls. The process, its network, and its peers stay healthy.

| Key | Default | Meaning |
|---|---|---|
| `write_bps` | `4096` | Maximum bytes written per second. |
| `write_iops` | none | Maximum write operations per second. |
| `read_bps` | none | Maximum bytes read per second. |
| `device` | found from the host | The disk as `"MAJ:MIN"`, if Caraxes cannot find it. |

An fsync takes about *bytes ÷ write_bps* seconds. The default of 4096 bytes per second is almost a stop of the disk. A
limit of some MiB per second is a slow disk.

```yaml
nemesis:
  events:
    - { at: 4m, fault: slow-disk, target: camus1, duration: 30s }                      # disk stops
    - { at: 7m, fault: slow-disk, target: camus2, duration: 60s, write_bps: 2097152 }  # 2 MiB/s
```

How it works:

- Caraxes finds the disk of the Docker volumes from `/proc/self/mountinfo` and `/sys/dev/block`. For a partition, it
  uses the parent disk, because `io.max` applies to disks.
- Caraxes sets and removes the limit through the update API of the Docker Engine. Membership of the `docker` group is
  sufficient; `sudo` is not necessary.
- Caraxes reads the cgroup file of the host after each change, to make sure that the limit is correct.

> **Warning:** Do not create or remove a container while a node has a disk limit. The removal of a container syncs its
> file system and waits for the slow node. The Docker daemon then stops all later `docker run` and `docker create`
> commands, and the heal can stop too. `exec`, `inspect`, `kill`, and the update API continue to work.

The fault refuses to start on a `data_tmpfs_mb` cluster, because tmpfs writes do not go to a disk. Example:
`scenarios/bank-slow-disk-pause-nvme.yml`.

## `disk-corrupt`

The fault stops the node with SIGKILL and damages one file in its data volume. The heal restarts the node. The test is
what the node does with the damaged file at the restart.

| Key | Values | Default |
|---|---|---|
| `damage` | `bit-flip`, `truncate-tail`, `truncate-middle`, `chunk-shuffle`, `chunk-duplicate`, `chunk-replace` | (required) |
| `damage_layer` | `store` (the key-value store), `wal` (the Raft log) | `store` |
| `damage_file` | `sst` (the largest SST file), `live-log`, `closed-log`, `manifest` | `sst` |
| `damage_seed` | Any integer. The same seed gives the same damage. | `1` |
| `damage_count` | The number of bits for `bit-flip`, or of chunks for `chunk-shuffle`. | `2` |

A RocksDB store has no SST file until it writes its memtable to disk. Thus, a scenario usually kills and restarts the
node first: the restart writes the recovered rows to an SST file. If the target file does not exist, the fault fails
and damages nothing.

Each damage adds one line to `storage-damage/storage-damage.jsonl` in the cluster run directory. The line has the file,
its length, its SHA-256 before and after, and the seed.

> **Important:** The runner only logs the error of a fault. A run without a line in `storage-damage.jsonl` tested
> nothing, whatever its verdict says.

The fault does not damage files while the node runs, and it does not remove writes that are not synced to disk.
