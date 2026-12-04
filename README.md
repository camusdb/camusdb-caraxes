# Caraxes

[![nightly-append](https://github.com/camusdb/camusdb-caraxes/actions/workflows/nightly-append.yml/badge.svg)](https://github.com/camusdb/camusdb-caraxes/actions/workflows/nightly-append.yml)

Jepsen-style reliability/chaos testing harness for [CamusDB](../camusdb). Caraxes orchestrates a
Docker cluster of CamusDB nodes from a declarative YAML spec, drives SQL load through
`CamusDB.Workload`, injects faults (kills, partitions, latency, membership changes), and renders a
verdict from the run's artifacts.

Standard test posture: **replication factor 3, leader balancer on**.

## Requirements

- .NET 10 SDK
- Docker with `docker compose`
- A CamusDB checkout (default `~/camusdb`) — the image is built from its `docker/Dockerfile`

## Usage

```bash
# bring up a 3-node RF=3 cluster, wait until every node is ready, print status
dotnet run --project Caraxes -- up --spec scenarios/cluster-3.yml

# health + placement table
dotnet run --project Caraxes -- status --spec scenarios/cluster-3.yml

# one node's logs
dotnet run --project Caraxes -- logs --spec scenarios/cluster-3.yml --node camus2

# tear down (containers, network, volumes)
dotnet run --project Caraxes -- down --spec scenarios/cluster-3.yml

# run a full scenario: cluster up -> seed -> workload -> verdict -> teardown
dotnet run --project Caraxes -- run --scenario scenarios/smoke-optimistic.yml
```

`run` stands the cluster up, seeds the dataset with `CamusDB.Workload init`, drives the measured
`run`, collects its artifacts under `runs/scenarios/<name>/artifacts/`, writes a `scenario.json`
verdict, and (unless `teardown: false`) tears the cluster down. It exits 0 on PASS, 1 on FAIL. The
workload runs in a one-shot container attached to the cluster's Docker network, so it reaches nodes
over TLS by their in-cluster DNS names without any host-side certificate trust changes.

A scenario file embeds a `cluster:` block (the same keys as a cluster spec) and a `workload:` block
(`rows`, `mode` open/closed, `duration`, `warmup`, `workers`, `target_ops`, `read_percent` /
`write_percent`, `locking`, `isolation`, `expect_faults`, …). Workload `locking`/`isolation` inherit
the cluster's when left blank. See `scenarios/smoke-*.yml`.

### Nemesis (fault injection)

A scenario may add a `nemesis:` block that drives faults concurrently with the workload, writing a
`timeline.jsonl` of every injection and heal (each stamped with an offset from the workload's start,
so a later verdict stage can correlate faults with the workload's per-second `intervals.csv`).

Fault kinds: `kill` (SIGKILL, restart on heal), `stop` (graceful), `pause` (SIGSTOP freeze), `backup` (an online
backup on the node, see below), `add-node` (boot a replacement that joins the cluster, seeded from a backup, see below),
`partition` (iptables-isolate a node from all peers), `slow` / `loss` (tc netem latency / packet
loss), `fill-disk` (exhaust a node's `/data` until ENOSPC — needs a size-capped tmpfs data mount, see
below), `slow-disk` (cap one node's block writes with cgroup `io.max` — a slow or paused device, see
below), `disk-corrupt` (damage one data file of a SIGKILLed node, restart on heal, see below), `clock-skew` (move one
node's wall clock forward or back, see below), `remove-node`
(drain via `/v1/cluster/leave`, a one-way scale-down), `sql` (an online schema change or bulk write, see
below), `migrate` (a schema migration in one transaction, see below), `kill-ddl-txn` (`KILL TRANSACTION` of the
transaction that holds the DDL lock, see the `ddl:` workload below), `pause-ddl-stager` (SIGSTOP the node of a DDL
migration with a staged constraint, see the `ddl:` workload below), and `split` (a range split of the workload's table
at a chosen moment, see below). Targets are a node name, `random` (seeded, reproducible), or `zone:<name>` (every node in a failure zone — the fault
applies to each, so `kill` of a zone kills the whole zone together). Every healable fault still in
effect when the workload finishes is healed on the way out, so the cluster is never left broken.

**Crash dumps.** Every node runs with the runtime's minidump enabled, written to `/dumps`, which is a
per-node host bind mount under the cluster's run directory (`runs/clusters/<name>/dumps/camusN/`). It
is a bind mount rather than a named volume so a dump survives the teardown's `down -v`, and it is
deliberately not under `/data`: on a tmpfs-backed rig `/data` vanishes with the container, which is how
the Kahuna 1.7.7 OOM dumps were lost. `%p-%t` in the name keeps every dump of a crash loop.

**Disk faults.** `fill-disk` needs a size cap to be meaningful, so set `data_tmpfs_mb: <MiB>` on the
cluster — each node's `/data` then becomes a RAM-backed, size-capped tmpfs the fault can exhaust. This
is for disk-pressure behavior, not durability (tmpfs is lost on restart). tmpfs pages are charged to
the container's memory cgroup, so a tmpfs-backed node needs a `memory_limit_mb` large enough for
process plus data; pair it with `gc_heap_hard_limit_mb` (the heap budget a 4096 MiB limit derives is
2458 MiB) so the larger container does not also inflate the heap and CamusDB's proportional caches.

**Heap budget and the storage engine.** With `memory_limit_mb` set and no `gc_heap_hard_limit_mb`, a node
gets `DOTNET_GCHeapHardLimitPercent` 60%, which leaves the rest of the container to the engine's native
memory: RocksDB's block cache and memtables, or, since SolariumDb 0.1.4, Solarium's memtable arenas and
cached data blocks. A node on SolariumDb 0.1.3 is the exception: its cache and memtables were managed objects,
a 4096 MiB leader with 768/256 MiB budgets died of a managed `OutOfMemoryException` 57 minutes into a fault
soak under the 60% budget (sol2) and passed at 3,072 MiB (sol3), so such a node needs an explicit
`gc_heap_hard_limit_mb`. An explicit pin always wins.

**In-window scan probe.** `workload.scan_probe_interval: 5s` (and optional `scan_probe_timeout` seconds) makes the
measured run issue `SELECT COUNT(*)` on every gateway at that interval over read-only, routing-pinned connections and
fail the run's validity on any short count — the check a post-load reconciliation can never make (CamusDB feature
e31cf9bc). `tools/p3c/count-probe.sh` is the manual, REST-based equivalent for a held cluster.

**Steady device regime.** `precondition_device_gb: <GiB>` (top level) streams that much fsynced ballast
to the device backing the run directory during the workload's warm-up and records `precondition.json`.
The benchmark host's NVMe serves the first ~30-35 GB of a run from a write cache and then changes
regime (fsync 0.4 → 1.9 ms), folding back only in idle gaps; filling the cache right before the measured
window puts every run in the same steady regime from its first second. `p3c regime` reports it and refuses
a run whose ballast finished after `measureStartUtc`. Preconditioned, unpreconditioned and tmpfs runs are
three different denominators; compare within one kind. See `scenarios/disk-full.yml` and
`scenarios/zone-failure.yml`.

**Slow or paused device (`slow-disk`).** Caps one node's block I/O with cgroup v2 `io.max` on the
disk that backs docker's named volumes, so every durable write the node issues — WAL appends, SST
flushes and the fsyncs behind them — waits at the block layer while the process, its network and its
peers stay healthy. An fsync then takes *bytes ÷ write_bps*: the default `write_bps: 4096` is a device
pause (one 4 KiB write per second; a node writing tens of KiB per operation stalls for the whole hold),
a few MiB/s is a merely slow disk. `write_iops` and `read_bps` cap I/O operations and reads the same
way. The cap is applied and lifted through the Docker Engine's container-update API (the per-device
throttle resources the CLI does not expose; docker-group membership is enough, no sudo), which rewrites
the container's own `io.max` line in place, and every write is read back from the host's cgroup tree to
confirm it took. **Nothing is created or removed while a node is throttled, and nothing may be:**
removing any container unmounts its overlay, which syncs the whole upper filesystem and waits behind the
throttled node's writeback; that stuck removal holds the daemon's layer lock, every later `docker
run`/`create` hangs, and a heal that needs one can never run (run `sd1`, 2026-09-14, wedged the host
for eighteen minutes that way before the update API released it). `exec`, `inspect`, `kill` and the
update API stay usable under a cap. Needs a **volume-backed** data mount: on a `data_tmpfs_mb` rig the
writes never reach a block device and the fault refuses to inject. The disk is derived from
`/proc/self/mountinfo` and `/sys/dev/block` (a partition is walked up to its disk, which is what
`io.max` keys on); `device: "MAJ:MIN"` overrides it on a host where that fails. This is the on-demand
form of the natural fsync pauses the benchmark host's NVMe produces under sustained load (CamusDB
`b83c72db`), targeted at a single node. `dm-delay` / `dm-flakey` corruption faults remain a follow-up
because they need root on the host. See `scenarios/bank-slow-disk-pause-nvme.yml`.

```yaml
nemesis:
  events:
    - { at: 4m, fault: slow-disk, target: camus1, duration: 30s }              # pause
    - { at: 7m, fault: slow-disk, target: camus2, duration: 60s, write_bps: 2097152 }  # 2 MiB/s
```

**Storage corruption.** `disk-corrupt` sends SIGKILL to the node, never a graceful stop, and damages one
file on its volume. A heal restarts the node, and that is when the damage is judged. It needs a volume, because
a `data_tmpfs_mb` mount is gone once the container stops.

| Key | Values | Default |
|---|---|---|
| `damage` | `bit-flip`, `truncate-tail`, `truncate-middle`, `chunk-shuffle`, `chunk-duplicate`, `chunk-replace` | required |
| `damage_layer` | `store` (key-value store), `wal` (Raft log) | `store` |
| `damage_file` | `sst` (the largest), `live-log`, `closed-log`, `manifest` | `sst` |
| `damage_seed` | any integer; the same seed gives the same damage | `1` |
| `damage_count` | bits for `bit-flip`, chunks for `chunk-shuffle` | `2` |

A RocksDB store holds no SST until a memtable flushes, so a scenario normally kills and restarts the node first:
the restart writes the recovered rows to an SST. If the file does not exist, the fault fails and damages nothing.

Each damage appends one line to `storage-damage/storage-damage.jsonl` in the cluster run directory with the file, its length
and SHA-256 before and after, and the seed. The runner only logs a fault's error, so **a run without this line
tested nothing, whatever its verdict says**. The fault does not cover damage during a run or lost unsynced writes.

**Clock skew (`clock-skew`).** Moves one node's wall clock by `offset_ms` (positive is ahead, negative
is behind; default +10 s, limit ±12 h) and moves it back to real time on heal. Containers share the host
kernel's clock, so a node's clock cannot be set; instead, with `clock_skew: true` on the cluster,
Caraxes layers a small shim (`tools/clockskew/skew.c`) on the node image as `<image>-clockskew` and
preloads it (`LD_PRELOAD`) into every node. The shim shifts `CLOCK_REALTIME`, `gettimeofday` and `time`
by the offset in the node's `/tmp/caraxes-skew` and leaves monotonic time, sleeps and timers alone.
libfaketime is not used: under .NET 10 it made `Thread.Sleep` and timed waits return at once. Each
inject measures the node's skew back and fails if the shim is not active; `docker exec <node> date`
prints the node's skewed time.

Only the wall clock moves, so this fault reaches CamusDB's HLC (Kommander `HybridLogicalClock` reads
`DateTimeOffset.UtcNow`) and the expiries built on it, and not Raft, whose elections and leases use
monotonic ticks. The HLC takes the highest clock it hears and persists a floor per partition, so a
forward jump on one node moves the whole cluster's HLC forward and stays after the heal. What each size
reaches: more than 5 s ahead skips the snapshot clock fence (`append-clock-jump.yml`); more than 15 s
expires write intents and locks in flight (`append-clock-jump-locks.yml`); minutes reach the wall-clock
gossip liveness and the 30 s schema-ack lease (`append-clock-jump-liveness.yml`).
`append-clock-skew-small.yml` (±2 s) is the control. A node set further back than the development
certificate's `notBefore` rejects its peers' certificates, which is why CamusDB's
`docker/certs/generate.sh` backdates it one day.

```yaml
cluster:
  clock_skew: true
nemesis:
  events:
    - { at: 15s, fault: clock-skew, target: camus1, duration: 20s, offset_ms: 10000 }   # 10 s ahead
    - { at: 45s, fault: clock-skew, target: camus2, duration: 20s, offset_ms: -2000 }   # 2 s behind
```

Two schedule forms — an explicit `events:` timeline or a seeded `random:` soak:

```yaml
nemesis:
  seed: 7
  events:
    - { at: 20s, fault: kill, target: random, duration: 20s }
```

`target: leader` is resolved when the event fires, from the `LeaderLocal` flags each node reports on
its placement: the node leading the most partitions is hit. If no node leads anything at that moment
(an election is in progress, which is common right after a WAL-stall step-down on a saturated
device), the runner keeps sweeping every 0.5 s for up to 10 s before it gives up on the fault, and
the timeline note records how many sweeps it took.

See `scenarios/kill-follower.yml`, `partition-and-slow.yml`, `soak-random.yml`. The verdict grades
internal errors by context: with no fault injected any internal error fails the run, but under a
fault a few client-side disposal races are tolerated as long as reconciliation (the real consistency
guard) still holds.

**Forced range split (`split`).** Divides one key space of the workload's table at its median key through
CamusDB's `POST /v1/cluster/split-range`, which runs the same quiesce, copy, hand-off and cutover the
load-based trigger runs. The trigger's timing is a function of load and settle windows, so a scenario that
needs a cutover inside another fault's window cannot rely on it. The nightly `bank-split` arm lost
acknowledged writes on 2026-11-08 only because the cascade happened to cut the row space over while one
node was dead: the restarted node caught up the source and the destination logs out of order, re-installed
a settled intent as a phantom holder, rejected the later one-phase bundles of those keys and served the rows
one revision behind once it led. Green nights had the same faults with the cutovers elsewhere.
`scenarios/bank-split-kill-window.yml` schedules the cutover inside the kill window, so that shape is a check
and not a coincidence.

Kahuna runs a split only on the node that leads the partition owning the range map, so the fault asks the
target first and then every other node, following the leader hint when an answer carries one; a dead or
partitioned target is simply skipped. A node that answers an error instead of a result (an HTTP 500) is
asked again when it is the node the last `NotLeader` answer named, because no other node can run the
split; any other node gives way to the next. A node that already answered `NotLeader` is asked again only
after half a second, so an election, in which every node answers that at once, does not use up the asks.
A refusal that can clear with time (the halves not yet settled, a quiesce that did not confirm, a transfer
that failed, a scan for the split key that did not settle) is asked again every half second until
`split_timeout_seconds` (default 60) or `split_retries` (default 60) run out; an indeterminate answer is
judged by the range count the next answer reports. A failed outcome names the last ask and keeps the error
of an earlier ask that a later answer followed. The call is loopback-only without authentication, so it
runs inside the node's network namespace like `leader-transfer`. The heal is a no-op that closes the window
`duration` later. Every outcome goes to the timeline and to the verdict, which fails the run when a
scheduled split did not commit: a cutover that never happened is the scenario's claim not happening.

| Key | Meaning | Default |
|---|---|---|
| `split_table` | the table whose key space to divide, in the workload's database | `workload_accounts` |
| `split_index` | an index name to divide that index's key space; omitted for the row space | row space |
| `split_timeout_seconds` | bound on the asks of one event | `60` |
| `split_retries` | asks before giving up, across the nodes tried | `60` |

```yaml
nemesis:
  events:
    - { at: 70s, fault: kill, target: camus1, duration: 20s }
    - { at: 76s, fault: split, target: camus3, duration: 10s }   # the row-space cutover lands while camus1 is down
```

### Fault correlation and resilience checks

For a run with faults, Caraxes correlates the `timeline.jsonl` fault windows with the workload's
per-second `intervals.csv` (aligned by the wall-clock anchor the workload writes to `run-meta.json`)
and computes, per fault: the peak error rate, whether the workload kept making progress (availability
under fault), and the **recovery time** — seconds from the heal until the error rate returns to
near-zero. These feed a `checks:` block of pass/fail rules (all defaulted):

```yaml
checks:
  max_recovery_seconds: 45          # every healed fault must recover within this
  min_recovered_throughput_fraction: 0.9  # and regain this share of its pre-fault throughput in that time (0 = off)
  require_recovery: true            # a fault that never recovers fails the run
  require_progress_under_fault: true # a total outage (0 ops) during a fault fails the run
```

The correlation is written to `analysis.md` and `scenario.json`.

### Divergent-apply check (every scenario)

Kahuna logs `Same-revision divergent apply for key … overwrites a different value already recorded at this
revision` when two committed log entries write different values to one key at one revision. The second record
replaces the first, so an acknowledged write is gone, and Kahuna continues. Caraxes scans the captured node logs
for that line after every run, for every workload, and fails the scenario when it finds one. The matched lines go
to `run/divergent-applies.txt`.

```yaml
checks:
  require_no_divergent_apply: true  # default; false only for a run that reproduces the defect on purpose
```

The check needs the node logs (`capture_node_logs`, on by default). Without them the verdict says the check did
not run; it does not pass silently. It was first seen in an Elle run under a pause fault, where the history held
an acknowledged append that no later read contained.

### Stale-base commit check (every scenario)

Kahuna reports a commit that used a stale base with two lines, and Caraxes grades each one by whether the nodes
agree on it:

- `Stale-base veto arrived late for transaction … an acknowledged stale-base commit`: a replica found that a
  recorded commit was validated against a revision below its own committed head. When two or more nodes report
  the same transaction and key, the commit's coordinator read a stale row and the write between the two revisions
  is lost; the run fails. A late veto that one node reports alone is listed and not graded: a node that replays
  its backlog after a restart reports it for commits its peers took in order, and no write is lost.
- `Bundled commit of transaction … rejected at apply on partition P: bundled prepare for key … is not held by
  transaction …`: a node refused a one-phase commit at its apply. Every replica reaches that verdict together, so
  a rejection that exactly one node reports is that node not applying a commit its peers applied; the run fails.
  A rejection that more than one node reports is listed and not graded.

```yaml
checks:
  require_no_stale_base_commit: true  # default; false only for a run that reproduces the defect on purpose
```

The matched lines go to `run/stale-base-commits.txt`, and the check needs the node logs like the divergent-apply
check. Both lines were first seen together in the nightly `bank-split-kill-window` run of 2026-11-22: the restarted
node rejected 17 bundles its peers had committed, led the split's destination partition, and the two other nodes
reported three late vetoes for the three rows the reconciliation found one write short. The passing `append-split`
run of 2026-11-23 holds 115 late vetoes, all on its restarted node.

### Backups under load (`backup` fault and `backup_verify`)

`cluster.backups: true` turns CamusDB's backup and point-in-time-recovery API on for every node: a host bind
mount at `/backups` (one per node under the scenario's run directory, so the artifacts outlive the container
and a tagged run keeps its own), `kahuna.backup_dir: /backups/catalog`, `kahuna.restore_root: /backups/restore`
and `kahuna.backup_cluster_id` set to the cluster name. The PITR window, the base-snapshot cadence and retention
go through the `kahuna:` passthrough. A bind mount rather than a directory under `/data` on purpose: the question
a backup scenario asks is whether what was written can be read back after the cluster is gone. The cost is that
the base image is a copy, not a hard link (RocksDB hard-links a checkpoint only within one filesystem), which is
what a production backup to a separate volume pays too.

The `backup` nemesis fault is the operator's cron job scheduled as a fault, so the correlator grades what it cost.
`backup_kind` is `incremental` (the default: it chains on the newest backup in the target node's own catalog, and
starts the chain with a full when the catalog is empty), `full`, or `coordinated` (the cluster-wide consistent cut,
accepted only by the meta-partition leader; the fault retries on the other nodes when the target is not it). The
window runs from the request to `duration` after it returns, so keep `duration` short. Each backup's id, kind,
parent, partitions and elapsed time go to the timeline, and a substitution (an incremental the engine turned into
a full) is written there in capitals. Backups are node-local, so a chain lives on the node that took it. The
request runs from the node's loopback like the topology mutations (the endpoints are loopback-only without
authentication). A failed request is a nemesis error with no window, and the verification below counts it.

```yaml
cluster:
  backups: true
  kahuna: { pitr_window_seconds: 7200, base_snapshot_interval_seconds: 1800 }
nemesis:
  events:
    - { at: 3m, fault: backup, target: camus1, duration: 5s }                     # empty catalog: a full
    - { at: 7m, fault: backup, target: camus1, duration: 5s }                     # incremental on it
    - { at: 11m, fault: backup, target: camus1, duration: 5s, backup_kind: full }
backup_verify:
  node: camus1                   # default: the node the schedule names most, else camus1
  final_incremental: true        # one closing incremental once the load has stopped
  restore: true                  # POST /v1/restore into the node's restore root
  boot: true                     # the rehearsal: needs teardown: true and every node hosting every range
  require_unbroken_chain: true   # every backup the run took must still be in the leaf's chain
  restore_timeout_seconds: 3600  # the node aborts a restore whose request is cut off; cover the whole replay
checks:
  min_throughput_under_fault_fraction: 0.8   # in-window mean ops/s must stay above this share of the pre-fault median
```

`backup_verify` is the no-data-loss proof, run after the workload: one closing incremental on the node; the live
ledger fingerprint (rows, `SUM(balance)`, `SUM(version)`, `MAX(version)` over the dataset) read from the live
cluster; the chain ending at the newest backup resolved and checked (a full at the root, every link readable, no
substitution, and — with `require_unbroken_chain` — every backup the run took on the node still in it); the chain
restored on the node; then, after teardown, the **disaster-recovery rehearsal**: the same fleet is brought back up
with every node's data root copied from the restore, and the fingerprint read from every node and compared with
the live one. Equal on every node, with the run's own reconciliation passed, is the claim. `SUM(balance)` alone
cannot carry it — every transfer conserves it, so a restore that dropped the last ten minutes conserves it too;
`SUM(version)` rises with every transfer and is what a lost tail shows up in. Every finding goes to the verdict and
to `backup-verify.json`; a step that could not run fails the run rather than being skipped.

**Replacing a node from the chain (`add-node`).** The operator's recovery as a fault: a `kill` with
`heal: false` (or a `remove-node`) takes a node away for good — the cluster evicts a dead member on its own,
5 s suspicion plus 30 s grace by default — and an `add-node` scheduled after it boots a replacement that joins
the survivors through CamusDB's `--join-existing`. With `seed_from_backup: true` (the default) the fault takes a
closing incremental on the target node, restores that chain on the target into its restore root, copies the
restored data root into the joiner's data directory and the chain's links from the target's catalog into the
joiner's backup mount (only those: a catalog holds every backup the node ever took), and
boots the joiner with `--pitr-bootstrap-from` naming the closing backup: the node replays the chain and writes the
restored index into its empty WAL before Raft starts, so it presents at that index and the leader ships only the
delta since the backup. The injection's outcome says whether the seed was honoured (CamusDB's "Seeded the node"
line present, no "presence frontier 0" line in the joiner's log). With it off the joiner starts empty and is
seeded by snapshot. The joiner takes the next
free `camusN` slot (`node_name` picks one; it must be within `spare_certs`, which the certificate's SANs cover),
runs the same image, config, environment and mounts as the fleet, and is removed at teardown. The injection
returns when the node reports ready, which CamusDB does only once Kommander has promoted it to Voter; its seeds
are the fleet nodes answering `/ping` at that moment. After the workload, `backup_verify` reads every joined
node: a Voter in the chain node's roster, ready, hosting the cluster's partitions, and reading the live ledger
exactly, or the run fails. See `scenarios/bank-backup-replace-node-preflight.yml`.

```yaml
nemesis:
  events:
    - { at: 20s,  fault: backup,   target: camus1, duration: 5s }
    - { at: 40s,  fault: kill,     target: camus3, heal: false }
    - { at: 100s, fault: add-node, target: camus1, duration: 5s, seed_from_backup: true }  # boots camus4
```

`checks.min_throughput_under_fault_fraction` (default 0 = off) is the floor on throughput *inside* a window: the
recovery rules judge the tail after a heal, and for an operation that is not an outage the window is the whole
cost. A window whose bar was set on the host device's slow regime is reported as inadmissible, like the held rule.

See `scenarios/bank-backup-preflight.yml` (short, proves the whole path), `bank-backup-soak-nvme-rel1119pkc.yml`
(the incremental arm) and `bank-backup-soak-nvme-rel1119pkc-full.yml` (the full arm; a schedule of fulls sets
`require_unbroken_chain: false`, because its chain is one link long by construction).

### Online schema changes under load (`sql` fault and `schema_verify`)

The `sql` nemesis fault runs one SQL statement on its target node while the workload runs: an online schema change
(`CREATE INDEX`, `ALTER TABLE ... ADD COLUMN`, `ADD CONSTRAINT ... FOREIGN KEY`, `DROP INDEX`) or a bulk write
(`INSERT ... SELECT`, a large `DELETE`). It is scheduled like a fault, so a kill, partition or pause can be timed to
land inside it, and the correlator grades what it cost. The statement goes from the host to the node's REST port
(`/execute-sql-ddl`, `/execute-sql-non-query` or `/execute-sql-query`, by its leading keyword); a follower forwards
DDL to the schema leader, so sending each statement to a different node puts the forwarding in the path. The window
runs from the request to `duration` after it is answered; a schema change waits for its whole backfill, so the window
covers it. Two `sql` events on one node must not overlap (windows are keyed by kind and node).

A statement refused with a retryable code (`CADB0502`, `CADB0504`) is sent again with backoff, up to `sql_retries`
(default 10), and the attempt count goes to the timeline and the verdict. `expect` says what the statement must do:
`ok` (the default), `error` (it must be refused), or `any` (a fault scheduled into its window may cut it, and
`schema_verify` judges what it left). A statement whose outcome does not match fails the run.

`schema_verify` runs after the workload, on the live, quiescent cluster:

- **Convergence.** Every node must report each listed element in the same state, and the state must hold for
  `stable_seconds`, so a job a fault interrupted has been resumed or rolled back first. Then each element must match
  its `expect`: `present`, `absent`, or `either`.
- **Indexes.** The table is read through `@{FORCE_INDEX=pk}` and through `@{FORCE_INDEX=<index>}`, projecting the
  primary key, the key columns and the `INCLUDE` columns, and the two reads must hold the same rows with the same
  values (a covering index answers from its own entries, so a stale entry shows up as a value mismatch). Then
  `probe_rows` rows spread over the key space are looked up through the index at their current key, which catches
  an entry left at an old key even for a non-covering index. A `unique` index must also have unique keys.
- **Columns.** Every row must hold `value` (the workload never writes the column, so only the fill and the inserts'
  default can), with no NULL (`not_null`, default true), and with `distinct: true` no value twice (a function or
  identity default).
- **Foreign keys.** Present means `SHOW CREATE TABLE` renders the constraint (only a public one is rendered); no
  child row may reference a missing parent.
- **Assertions.** A query run on every node whose first value must equal `equals`.
- **The application's view.** `max_workload_errors` (default 0, -1 off) fails the run when the workload recorded
  non-retryable errors: an online change is meant to cost the application retryable conflicts only.
- **The coordinator's evidence**, from the node logs: an `Abandoning coordinator job` line fails the run, and
  `require_resume: true` fails it as VACUOUS when no node logged `Resuming coordinator job`, because then the fault
  missed the change it was aimed at.

The findings go to the verdict and to `schema-verify.json`. The bank ledger's own checks still apply, and they are
the lost-update guard for a column fill, which rewrites rows the transfers update.

```yaml
nemesis:
  events:
    - { at: 30s,  fault: sql,  target: camus2, expect: any, sql: "ALTER TABLE workload_accounts ADD COLUMN tier INT64 NOT NULL DEFAULT (7)" }
    - { at: 36s,  fault: kill, target: camus2, duration: 15s }    # the node holding the request
    - { at: 56s,  fault: kill, target: camus3, duration: 15s }    # rolling: one of them leads the schema partition
    - { at: 76s,  fault: kill, target: camus1, duration: 15s }
    - { at: 130s, fault: sql,  target: camus1, expect: any, sql: "ALTER TABLE workload_accounts ADD COLUMN tier INT64 NOT NULL DEFAULT (7)" }
schema_verify:
  require_resume: true
  indexes: [ { table: workload_accounts, name: acct_balance, columns: [balance], include: [version] } ]
  columns: [ { table: workload_accounts, name: tier, value: "7" } ]
  foreign_keys: [ { table: workload_holds, name: fk_holds_account, column: account_id, parent: workload_accounts } ]
  assertions: [ { sql: "SELECT COUNT(*) FROM workload_holds WHERE amount < 20", equals: "0" } ]
```

There is no HTTP surface that names the schema leader, so a scenario that must kill the coordinator kills every node
in turn while the change runs, and `require_resume` proves one of the kills landed. Re-sending the cut statement after
the faults heal (`expect: any`) and requiring the element `present` proves a cut change either finished or rolled back
cleanly enough to run again. See `scenarios/schema-preflight.yml`, `schema-add-column-kill.yml` and
`schema-index-kill.yml`.

### Schema migrations in transactions (`migrate` fault)

The `migrate` nemesis fault runs one schema migration in one explicit transaction on its target node while the workload
runs: an index on the table the workload writes (an online build), a new table with a row, a new column, and a row that
uses it, then COMMIT (or ROLLBACK, with `rollback: true`). It needs `transactional_ddl_enabled` on the nodes, through the
`camusdb:` passthrough. `migration` numbers the migration, and its objects carry the number, so each event needs a number
of its own. A migration refused with a retryable code is run again from BEGIN, up to `sql_retries` times; a COMMIT that
answers `CADB0509` is sent again on the same transaction; a COMMIT that nobody answers is left as it is.

After the workload, every live node must show each migration whole or absent: the table with its row, the column, the
index with one entry for each row, and the row of the log table, all or none. All nodes must agree. A migration whose
COMMIT answered ok must be whole; one that was refused or rolled back must be absent; one without an answer may be
either. Then every node must accept a schema change, which a change set left pending or a DDL lock left held would
refuse. A run in which no migration committed fails as VACUOUS. The findings go to the verdict and to
`migration-verify.json`.

```yaml
cluster:
  camusdb: { transactional_ddl_enabled: true }
nemesis:
  events:
    - { at: 45s, fault: migrate, target: camus2, migration: 3, sql_timeout_seconds: 60 }
    - { at: 46s, fault: kill,    target: camus2, duration: 12s }    # the node that runs the transaction
```

See `scenarios/schema-transaction-kill.yml`.

### Transactional DDL workload (`ddl:`)

A `ddl:` block runs a transactional-DDL workload from the host, beside the scenario's workload, and checks its history
against the contract of CamusDB's transactional DDL (`docs/transactions-locking-and-isolation.md` §9.7,
`docs/distributed-schema-architecture.md` §9.2). It runs on the host because the gRPC transaction session has no DDL
entry point, while the REST routes take DDL on a transaction handle, and because one process gives every client one
clock, which the real-time checks need. That clock starts with the nemesis, so the history and `timeline.jsonl` line up.
The workload beside it keeps the shared tables under writes; with `kind: bank`, its ledger checks still apply.

Clients:

- **Migrators** (`migrators`) run one template at a time in an explicit transaction on a random node, and end it with
  COMMIT, ROLLBACK (`rollback_percent`) or nothing (`abandon_percent`: the client walks away and the transaction holds
  the DDL lock until it is killed or the run ends). A migration refused with `CADB0502` or `CADB0504` runs again from
  BEGIN as a new migration with a new id, up to `retries`. A COMMIT answered `CADB0509` is sent again on the same
  transaction, and a COMMIT that nobody answers leaves the migration `unknown`.
- **Observers** (`observers_per_node`) are bound to a node each and read the templates' objects, one statement per read,
  so a read binds one schema and one snapshot.
- **Writers** (`writers`) write rows that a staged constraint must refuse, and valid rows that nothing may refuse.
- **Autocommit** clients (`autocommit`) create and drop tables and build an index outside transactions: the path that
  shares the DDL lock.

Templates (`templates:` gives each a weight). Every object and row a migration makes carries its id.

| Template | Inside the transaction | What a read must never see |
|---|---|---|
| `chain_view` | COMMENT on the chain's rows table (takes the lock), read the list a view returns, replace the view with the list plus its id, insert a row keyed by its id | two commits that read the same list (a lost schema update), a list next to a different number of rows |
| `chain_cols` | read a table's columns (pins its layout), then add a column named for its id | the same, through the pin check of the first schema statement |
| `chain_view_unlocked` | `chain_view` with the read before the first schema statement | reported as the `view-pin` finding: schema pins cover tables, not views |
| `swap` | fill a new table, drop the live one, rename the new one into its name | the live name missing, two generations, a partial one |
| `rename` | `a → mid → b` with its column and a pointer row | the middle name, a name with another name's column, a pointer that disagrees |
| `create_fill` | a table, its rows, an index, a filled column and a CHECK; later a drop | a table without all of its parts |
| `drop_rollback` | drop a table (after updating rows), an index or a column and roll back; or drop and recreate with the same contents and commit | a row, an index entry or the column missing |
| `shared_index` | `CREATE INDEX` on `shared_table` (an online build), commit or roll back; or drop it | the index readable before COMMIT, short an entry, or there after ROLLBACK |
| `shared_constraint` | CHECK, NOT NULL or FOREIGN KEY staged on the writers' table; or dropped | a row accepted while the constraint was in force, refused while it was not |
| `objects` | sequences, views, inline functions and triggers (`object_kinds`) created, replaced and dropped | a version that was never committed, or replaced |

The checker treats each slot as a register whose versions are the migrations that write it, in the order of their
COMMITs, and each chain as a list register held in the schema alone. Violations, which fail the run:

- `dirty-read`: a version of a migration that never committed. `early-read`: one whose COMMIT was not sent before the
  read ended. `stale-read`: an older version after a COMMIT that replaced it was answered (when COMMIT returns, every
  live node has the change). `impossible-read`: a value no version held.
- `fractured-read`: part of a migration without the rest.
- `non-monotonic`: a read that goes back behind what a read that ended before it began saw, through a table every
  migration of the slot changes. Such a read waits for a pending change set, so this cannot happen.
- `lost-schema-update`, `non-serial-schema`, `chain-divergence`: a chain that is not one serial history, or a commit
  missing from it.
- `ddl-lock-overlap`: two committed DDL transactions of one database that held the DDL lock at once. A transaction whose
  only change is a staged CHECK or NOT NULL is left out; it proposes no change set.
- `constraint-window`: a row accepted while a staged constraint was certainly in force, or refused by one that was
  certainly not there.
- `kill`: a transaction that `KILL TRANSACTION` ended, and that committed.
- `flip`, `branch`, `end-state`, `stall`: see below.

Findings are reported and fail the run only when `fail_on` names their class:

- `non-monotonic-unfenced`: the same going back through a new name, a view, a sequence or a function. Nothing fences
  these: a node resolves a name that is not in the shared schema without waiting for a pending change set
  (`TableOpener`), so between the first node's publish and COMMIT's return one node can show a new table and another not.
- `view-pin`: the anomalies of `chain_view_unlocked`.
- `unexpected-refusal`: a migration refused with a code the templates do not expect.
- `autocommit`: an autocommit statement refused with such a code.

After the workload, on the quiescent cluster, the driver waits for no transaction to hold the DDL lock
(`SHOW CLUSTER TRANSACTIONS`). It then reads every slot the run touched on every node until two reads `stable_seconds`
apart agree, and requires each node to accept a schema change. At the end, every node must show the last committed
version of every slot (`end-state`). A COMMIT without an answer is settled by what the reads show, as Jepsen does for
operations of unknown outcome.

Setting flips (`setting_flips: [{ at, hold, outcome }]`) pause the migrators and the autocommit client, and turn
`transactional_ddl_enabled` off and on again. A transaction that changed the schema before the turn keeps its rule: its
tables stay invisible until it ends, then whole or absent on every node as its answer says. It ends before the next
transaction begins: that one, begun with the setting off, commits its schema statement at once (its table survives its
ROLLBACK), which would move the schema under the first and refuse its COMMIT with `CADB0502`, as documented. One begun
after the setting is on again rolls its schema statement back (`flip`).
`branch_every` forks a branch of the database at that interval while migrations commit, reads every slot in it, and drops
it. A branch is one instant of its source, so it must hold whole versions only (`branch`). `max_stall_seconds` fails the
run when no DDL transaction committed for longer than that while the migrators ran (`stall`); the longest stall is
always reported.

The verdict also reports the longest wait of a first schema statement for the DDL lock and how many waits saw a later
transaction take the lock and commit first, and, with `kill-ddl-txn`, the time from each kill to the next commit.

`require:` sets coverage; a run below it fails as VACUOUS:

- `commits_per_template`: committed migrations of each template.
- `base_moved`: migrations refused with `CADB0502`.
- `in_window_observations`: reads made while a migration of their slot was committing.
- `unknown_commits`: COMMITs without an answer.
- `resolver_lines`: node log lines of the resolver ending a change set its transaction left pending.
- `kills`: transactions killed while they held the lock.

The `kill-ddl-txn` nemesis fault finds a transaction that holds the DDL lock of the workload's database, preferring one
held on another node. It sends `KILL TRANSACTION` from its target, waiting up to `kill_wait_seconds` (default 20) for a
holder to appear.

The `pause-ddl-stager` fault freezes (SIGSTOP, as `pause`) the node of a migration that has staged a constraint on a
shared table and not sent COMMIT yet, waiting up to `kill_wait_seconds` (default 20) for one; it freezes nothing when
none shows up, and its target names no node. The heal thaws the node it froze, and both go to the history as notes.
`constraint_kinds` (any of `ck`, `nn`, `fk`; all three by default) limits the kinds `shared_constraint` stages and the
writers break, and `stage_hold_ms` keeps a `shared_constraint` transaction open that long after its staged constraint
answered. A staged constraint must refuse from its statement on until its transaction ends, except that a transaction
whose lock lapsed holds it only until another transaction's first schema statement takes the lock (the next holder
removes the elements of a transaction that lost the lock).

The history goes to `ddl-history.jsonl` in the run directory, and the findings to `artifacts/run/ddl-verify.json`.
`caraxes check-ddl --scenario <yml> --run <run dir>` checks a history again without a cluster.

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

See `scenarios/ddl-preflight.yml` (no faults), `ddl-contended.yml`, `ddl-kill.yml`, `ddl-pause-lease.yml` (pauses longer
than the DDL lock's lease), `ddl-kill-txn.yml`, `ddl-partition.yml`, `ddl-objects-flip-branch.yml` and `ddl-pause-stager.yml` (freezes aimed at a
staged NOT NULL).

### Bank-transfer invariant workload

`workload.kind: bank` swaps the shard-disjoint baseline for **transfers between two rows across the
whole keyspace** — real write/write contention, absorbed with a bounded retry. Because every transfer
conserves total balance and commits atomically, `SUM(balance)` must be unchanged after the run; a
changed sum is direct evidence of an atomicity break. This invariant is checked post-run and is
**never waived** — unlike conflicts, an atomicity violation is a correctness failure a chaos run must
catch. See `scenarios/bank-kill.yml`.

### Delete workload (`tokens`)

`workload.kind: tokens` is the bank transfer for deletes. A table of its own, `workload_tokens`, holds
`workload.tokens` rows (default 2,000), one per slot. Each write is a **move**: it reads a slot's row through
the non-unique slot index, `DELETE`s it (the delete must match the row just read; a racing move that got there
first sends this one back to `BEGIN`), and `INSERT`s the successor at the next generation, in one transaction.
The successor's key is either a fresh key, the key just deleted (reuse inside the transaction), or the key
the slot's previous move deleted (reuse of a key whose delete an earlier transaction committed). Each read is
a serializable read-only transaction (CamusDB's snapshot, whatever isolation the moves run at) that looks one
slot up and must find exactly one row. At read committed a statement reads the latest committed version of each
key, so an index lookup and its row fetch may straddle a move; a snapshot may not.

The table holds exactly `tokens` rows at every committed state, so the checks are exact and never waived:

- **In the window.** The scan probe counts `workload_tokens` alongside the dataset on every gateway, inside a
  snapshot (the dataset counts are unchanged); a count
  above the token count (`over`) is a deleted row seen next to its successor, a count below it a lost one. A
  read-only lookup that finds no row or two fails the run.
- **After the run**, against the workload's journal (`token-ledger.csv`): every slot holds exactly one row (two
  is a committed delete that came back, or a double spend; none is a lost insert); its generation lies between
  the moves that committed and those plus the moves whose commit had no verdict (below is a lost committed
  move, above a move the client saw fail that applied); no two moves committed from one generation; and the
  slot index holds exactly the primary key's rows.

The index is deliberately not unique: two moves of one generation that both commit leave two rows, so the only
thing preventing a double spend is the engine's conflict detection on the deleted row. The seeded dataset is
created and reconciled as usual and left untouched. The verdict goes to `reconciliation.json` (`Tokens`) and the
scenario notes. See `scenarios/tokens-preflight.yml`, `tokens-faults.yml`, `tokens-split.yml` and
`tokens-leader-churn.yml` (leaders paused and killed every 25 s, the scan probe every second).

### Many-table workload (`fanout`) and range auto-split

`workload.kind: fanout` is the bank transfer spread over many tables. `workload.tables: N` cuts the
seeded rows into N contiguous blocks, one table each, and every transfer moves its two legs between
two *different* tables. Two things follow:

- **Every partition carries write traffic.** A table (and each of its eligible secondary indexes) is
  one key space, so the single-table dataset lives on one partition under hash routing and on one
  range under key-range routing. N tables occupy N key spaces.
- **The conserved sum is a whole-dataset sum.** Reconciliation reads `SUM(balance)` per table and
  compares the total, because a transfer's two legs land in different tables. The invariant is
  otherwise identical to `bank`, and still never waived.

`tables` must not exceed `rows` (an empty table is created and never used, so the run would test less
than it claims), and `fanout` needs at least 2. The same `tables` value is passed to the seeding
`init` and the measured `run`, so they cannot disagree about the schema.

This is what makes **range auto-split** reachable: a range only divides when it holds enough keys, or
when its partition is saturated. Turn it on in the `cluster:` block —

```yml
cluster:
  key_range_sharding: true   # a hash-routed space has no range descriptor to split
  partitions: 4              # a child range needs a partition to move to (2 is the minimum)
  leader_balancer: true      # nothing else moves the child leader off the hot node
  kahuna:
    range_split_threshold: 2000       # count branch: keys in a range before it is a candidate
    range_split_min_range_size: 250   # the threshold must be at least twice this
    range_split_load_threshold: 200   # load branch: sustained log ops/sec for a hot partition
    enable_load_reports: true
```

Both branches are off unless a threshold is set, and a node whose preconditions are unmet logs one
warning per cause and **starts anyway** — so a misconfigured split scenario looks like a working one
until `SHOW ENGINE STATS` reports `kahuna.range.splits` of zero. Check that counter before reporting
a split run as a pass. See `scenarios/split-preflight.yml` (short, fault-free, proves the path),
`scenarios/split-optimistic-45m.yml` (the fanout soak), and
`scenarios/bank-optimistic-split-45m.yml` (the bank soak with only the split settings changed, so it
compares directly against the bank runs). CamusDB's `docs/key-range-sharding.md` documents the
engine side.

**Vacuity checks.** `checks.require_split: true` fails a run as VACUOUS when no partition appeared in
the placement samples taken while the workload ran (a split allocates a new partition for its child
range), and `checks.require_replica_move: true` fails it when no partition's placement generation rose.
Splits during the seeding `init` do not count. Use them on any scenario whose claim is "correct while
ranges split" or "correct while replicas move": a three-node cluster at replication factor 3 hosts every
range on every node and never moves a replica, and a missed split precondition starts anyway. See
`scenarios/append-split.yml`, `bank-split.yml`, `append-placement.yml` and `bank-placement.yml`, which run
in the nightly.

### Elle history checking (`append`)

`workload.kind: append` runs Elle's list-append workload over SQL. Each transaction reads and appends
to a few contended lists in a table of its own (`elle_append`). The workload writes every attempt to
`run/history.edn` as a Jepsen history: an invoke line, then an `ok`, `fail` or `info` line. After the
cluster is torn down, elle-cli checks the history for dependency cycles. That finds lost updates, write
skew, read skew, and aborted or dirty reads, which no conserved sum can see.

```bash
tools/elle/build.sh     # once: builds the pinned elle-cli jar with Leiningen in Docker (needs no local Java)
tools/elle/validate.sh  # checks that build against histories whose verdicts are known
dotnet run --project Caraxes -- run --scenario scenarios/append-smoke.yml
```

The checker is built, not downloaded. The last elle-cli release (0.1.11, 2026-09-01) bundles Elle
0.2.7 and Bifurcan 0.2.0-alpha7; Jepsen 0.3.15 (2026-10-16) fixed a safety defect in Elle's
rw-register checker that came from two Bifurcan defects, and the fix is Elle 0.2.8 with the repaired
Bifurcan. `build.sh` builds elle-cli at the commit that moved to Elle 0.2.8 and refuses a jar that
bundles anything else. `validate.sh` then runs it over `tools/elle/fixtures/`: a clean rw-register
history, an aborted read (G1a), an intermediate read (G1b), a lost update (G2-item), a write skew and
a phantom recorded the way the predicate workload records them, a clean list-append history, a G1c
and an incompatible order. Every verdict must match; the nightly workflows run it before any cell.

The check runs `java` from the `eclipse-temurin:21-jdk` image, so the host needs Docker only. It
must be a JDK image: the JRE image has no `jdk.random` module, and elle-cli cannot load without it.
Cycle diagrams are off by default (`elle.plots: false`), because they need Graphviz, which the image
does not have. It writes `elle-result.json`
(elle-cli's full analysis) and, for an invalid history, the anomaly explanations and cycle plots under
`run/elle/`. The scenario passes only when Elle's `valid?` is `true`. `false` fails it. `unknown` (a
cycle search that timed out) also fails it, because elle-cli exits 0 for `unknown`.

```yaml
workload:
  kind: append
  append_keys: 8                  # lists active at one time; fewer = more contention (default 10)
  append_max_writes_per_key: 64   # appends before a slot moves to a new key (default 64)
  append_max_txn_length: 4        # most steps per transaction (default 4)
  read_percent: 20                # read-only list-append transactions
  write_percent: 80
elle:
  consistency_models: ""          # default: serializable, or read-committed for read_committed runs
  anomalies: ""                   # extra anomalies to search for, e.g. G1a,G1b
  cycle_search_timeout_ms: 0      # 0 = elle-cli default (1000); raise it if the verdict is unknown
  heap_mb: 0                      # JVM -Xmx; 0 = JVM default
  plots: false                    # cycle diagrams; needs an image with Graphviz
```

The default model is `serializable`, not `strict-serializable`. A read-only snapshot can lag a write
that already returned. Set `consistency_models: strict-serializable` when real-time order is the claim
under test. The seeded dataset is still created and reconciled, and the append shape leaves it
untouched. See `scenarios/append-*.yml`.

### Elle without faults: rw-register, predicate reads, every wire mode (`rw`, `predicate`)

Black-box isolation testing of other databases found most defects on one node, with one client and no
faults, and one published analysis saw a stale read once in about 300,000 transactions. These arms run the engine alone, with no nemesis, and
record every attempt for Elle:

- `workload.kind: rw` is Elle's **rw-register** workload: blind writes and point reads of single rows.
  It reaches the point-read and point-write paths that list-append does not. `rw_key_type` puts the
  key in an `INT64`, `STRING` or `NUMERIC` primary key (a table each); `rw_access` chooses the access
  path: `pk`, `secondary` (an unindexed copy of the key, a scan with a filter), `index` (an indexed
  copy) or `join` (through a reference table). Writes are blind `UPSERT`s on the `pk` and `join` paths
  and an `UPDATE` located by the copy column, with an `INSERT` when it matched nothing, on the others.
- `workload.kind: predicate` reads whole **groups of rows by a predicate** (`WHERE grp = @g` on an
  index, `WHERE grp2 = @g` on a scan, or `WHERE k BETWEEN lo AND hi` on the primary key;
  `predicate_read`) and writes single rows into groups. A group owns a known universe of
  `predicate_group_size` keys, so a group read is recorded as one register read per key: the value of a
  present key, `nil` for an absent one. That is what lets the point-key checker see a phantom (a key
  absent, then present, inside one transaction) and write skew (two transactions that each saw the
  other's key absent and inserted). Inside an explicit or pipelined transaction every group read also
  runs `COUNT(*)` with the same predicate; under serializable isolation the count must equal the rows
  selected, and a difference fails the run. Rows are never deleted (`tokens` covers deletes).
- `workload.txn_mode` runs any Elle shape through a different server path: `explicit` (BEGIN, one
  round trip per statement, COMMIT), `autocommit` (no BEGIN; every statement its own transaction, so
  every Elle transaction is one step) or `pipeline` (the statements as pipelined frames, BEGIN first
  and the commit last). `rw_access` `secondary` and `index` cannot be pipelined.
- `workload.elle_key_distribution: exponential` makes the first active key take about half the steps
  (Jepsen's default); `rw` and `predicate` use it unless told otherwise, `append` is uniform.

**What rw-register can infer.** Every written value is unique across the run; every register starts as
`nil`, and a read of `nil` is a read of the initial version; the steps inside a transaction are ordered,
so a transaction that reads `k` and then writes `k` fixes the order of those two versions. Elle's
`:linearizable-keys?`, `:sequential-keys?` and `:wfr-keys?` options are not used (elle-cli does not
expose them, and Elle 0.2.7 documented a defect in them), so the checker never assumes a per-key order
from real time or from the client's process. A stale read of an older version with no other link is
therefore not an Elle finding on these arms; it is for the final-state check below and for the
strict-serializable arm.

**The final-state check.** After the writers stop, the workload reads every key it touched back and
judges it against its ledger of every attempted write, then folds the verdict into
`reconciliation.json`. A list must hold every acknowledged append exactly once (a missing one was lost
for good); a register must hold a value some acknowledged or unresolved write produced, never one the
server refused and never one no write produced. Every key is read by primary key and by the indexed
copy (and by the join on the join arm); a disagreement is an access-path mismatch. A row count over the
run's key range catches an extra row that no point read reaches, such as a duplicate primary key.
An unresolved (`:info`) write may or may not be there and is never classed as aborted. The count of
**real-time stale finals** (a final value that a later-started acknowledged write should have replaced)
is reported, and fails the run only under a `strict-serializable` claim: serializability allows it.

**Forbidden anomaly sets, by level.** Read committed: G0, G1a, G1b, G1c (Elle's `read-committed`
model); G-single, G2-item, non-repeatable reads (Elle's `internal`) and the predicate `COUNT(*)` rule
are reported, not failed. Serializable: everything above plus G-single, G2-item, G2, `internal`, lost
update and the `COUNT(*)` rule; real-time order is allowed. Every level: the final-state findings.
`elle.gated: false` turns an Elle finding, the count rule and the real-time rule into
`MEASURED, NOT GATED` notes for an arm whose claim CamusDB does not make.

**Vacuous runs and volume.** `checks.min_committed_txns` fails a run whose history holds fewer
committed transactions than the floor (a wedged cluster passed two nights with three completed
operations). `workload.stop_after_completed` ends the measured window once that many operations
completed, so an arm is defined by a count instead of by a guess at the runner's speed; the rates are
computed over the time actually measured, and `elle.json` records the count, the rate and the wire mode.

```yaml
workload:
  kind: rw                        # or predicate
  rw_keys: 8                      # registers active at one time (default 10)
  rw_max_writes_per_key: 16       # writes before a slot moves to a new key (default 32)
  rw_max_txn_length: 4            # steps per transaction (default 4; 1 under autocommit)
  rw_key_type: int64              # int64 | string | numeric
  rw_access: pk                   # pk | secondary | index | join
  txn_mode: explicit              # explicit | autocommit | pipeline
  elle_key_distribution: ""       # uniform | exponential
  stop_after_completed: 0         # 0 = run the whole duration
checks:
  min_committed_txns: 1000        # VACUOUS under this many committed transactions
elle:
  gated: true                     # false = measured, not gated
```

The matrix files `scenarios/matrix-elle-{append,rw,predicate}-n{1,3}.yml` sweep locking × isolation
× wire mode (12 cells of 60 s each) on one node at replication factor 1 and on three nodes at factor
3; `.github/workflows/nightly-elle.yml` runs all six nightly, plus the four single-node kill arms
(`scenarios/rw-kill-rf1-*.yml`, one per `wal_sync_writes` × `wal_single_fsync_commit` setting; the
two with synchronous writes off are measured, not gated). The volume twins
`scenarios/matrix-elle-volume-*.yml` run each cell to a million committed transactions;
`.github/workflows/weekly-elle-volume.yml` runs one matrix file a week in rotation, one cell per job
(`caraxes matrix --matrix <file> --cell <name>`; `--list-cells` prints the names). The matrix report
carries each cell's committed transactions, measured seconds and Elle verdict beside its pass/fail.
The strict-serializable arm belongs to the consistency evidence campaign and is not repeated here.

### TPC-H-derived analytical workload (`tpch`)

`kind: tpch` is the one read-only, analytical shape: every operation is one of the 22 TPC-H queries
over the eight TPC-H tables. It measures the latency of each query, and it checks every answer.

```yaml
workload:
  kind: tpch
  tpch_scale: 0.1          # 1 is about 8.66 million rows; default 0.01
  tpch_queries: 1-16,18,22 # optional; empty runs all 22
  mode: closed             # required: workers = concurrent query streams
  workers: 4
  read_percent: 100        # required
  write_percent: 0
  duration: 10m
```

**Data.** `init` loads the tables from a seeded generator inside `CamusDB.Workload`. It follows the
specification's row counts, key structure and value distributions, but it is not dbgen, so the results
are not comparable with published TPC-H numbers or the official answer sets. CamusDB has no bulk
import: rows go in as multi-row `INSERT` statements over `tpch_load_connections` connections (default
8). The load records the row count of every table and the exact answers of Q1 and Q6 in a one-row
`tpch_meta` table, which also marks the load complete. `tpch_scale` must be at least 0.01.

**Check.** The data never changes after the load, so each query has one right answer. Before warm-up
the run executes every query once on the quiet cluster (the reference pass), compares the table counts
and the Q1 and Q6 answers with what the load recorded, and keeps the answers. Every later execution is
compared with its reference: integers, strings and NUMERIC values exactly, float64 values within a
relative 1e-9, rows as a multiset. The run fails when

- any execution returned different rows, in warm-up, the window or the drain. This is never waived,
  also under `expect_faults`;
- an enabled query has no verified execution inside the measured window. The run says nothing about a
  query it never finished, so give slow queries a long enough `duration` or leave them out.

A query cut by a fault counts as an error, like any other operation. Queries are taken in turn from one
cursor shared by all workers, so a run reaches every query. Under a nemesis, schedule the first fault
after the load and the reference pass.

**Artifacts** (under `artifacts/run/`): `tpch.json` (per query: executions, errors, mismatches, mean,
p50, p95, p99, max, and queries per hour), `tpch-reference.json` (rows, digest and time of each
reference), `tpch-mismatches.jsonl` (only when there was one), and a `Tpch` object in
`reconciliation.json`. `scenario.json` carries the `tpch.json` content. `summary.json` and
`intervals.csv` keep their shape, with all queries in the read figures.

**Timeouts.** The client's default request timeout of 10 seconds is too short for most of the queries;
the workload uses 600 seconds for this kind unless `request_timeout` is set.

**Deviations from the specification's query text**, each forced by CamusDB's SQL surface:

| Query | Deviation |
|---|---|
| all | Fixed validation parameters. Date arithmetic is folded into date literals (`interval '90' day (3)` is not in the grammar). |
| all | Decimal constants are `NUMERIC '...'` literals. A bare decimal literal is a float64, and Q6's `0.06 + 0.01` would exclude a discount of exactly 0.07. |
| Q15 | A common table expression instead of `CREATE VIEW`. |
| Q16 | `COUNT(*)` over a `SELECT DISTINCT` derived table; `COUNT(DISTINCT)` is not supported. |
| Q19 | The join and the predicates shared by the three branches are stated once, outside the `OR`. |
| Q22 | `substring(c_phone, 1, 2)`. |
| Q2, Q3, Q10, Q18, Q21 | A key is appended to `ORDER BY`, so `LIMIT` cuts at the same row every time. |

Money and quantity columns are bare `NUMERIC` (`DECIMAL(15,2)` is refused), keys are `INT64`, and there
are no foreign keys. Secondary indexes: `lineitem (l_partkey, l_suppkey)`, `orders (o_custkey)`,
`partsupp (ps_suppkey)`. Not included: the refresh functions RF1/RF2 and randomized substitution
parameters. See `scenarios/tpch-smoke.yml` and `scenarios/tpch-sf01-*.yml`.

### TPC-C-derived transactional workload (`tpcc`)

`kind: tpcc` runs the five TPC-C transactions in the standard mix over the nine TPC-C tables: New-Order
45 percent, Payment 43, Order-Status 4, Delivery 4, Stock-Level 4. It measures the latency of each
transaction, and it checks the consistency conditions of the specification before and after the run.

```yaml
workload:
  kind: tpcc
  tpcc_warehouses: 4       # default 1
  tpcc_scale: 0.1          # fraction of the specified cardinalities, 0.01 to 1; default 1
  workers: 4               # worker i is bound to warehouse i mod tpcc_warehouses
  read_percent: 0          # required: the mix is the workload's own
  write_percent: 100
  duration: 10m
```

**Data.** `init` loads the initial population of clause 4.3.3 from a seeded generator inside
`CamusDB.Workload`, as multi-row `INSERT` statements over `tpcc_load_connections` connections (default
8). At `tpcc_scale: 1` a warehouse has the specified size: 100,000 stock rows, 3,000 customers and 3,000
orders in each of ten districts (about 500,000 rows), plus 100,000 items shared by all warehouses.
`tpcc_scale` shrinks those cardinalities so a test loads in seconds; it is not a TPC-C scale. A one-row
`tpcc_meta` table records the seed and the size and marks the load complete, and `run` refuses a
database loaded with another one.

**Not a tpmC.** There are no keying or think times: a worker starts its next transaction when one ends.
`tpcc.json` reports New-Orders per minute, but that figure is not a tpmC and is not comparable with a
published TPC-C result. The specification's contention is about one active terminal for each warehouse,
so `workers` equal to `tpcc_warehouses` is the closest shape. More workers than warehouses put several
on one warehouse row, which every Payment writes: with 8 workers on 1 warehouse at serializable, 74
Payments were still in conflict after 30 retries in a two-minute run (2026-11-17).

**Transactions.** The three writing transactions run at the cluster's `isolation` and `locking`, and a
conflict is retried from a fresh `BEGIN` up to 30 times with a random, growing wait. A conflict that
outlasts the retries counts like any other conflict: it fails a run without `expect_faults`. Order-Status
and Stock-Level run on the serializable read-only snapshot at every isolation level.

**Check.** The run fails when

- a consistency condition is broken after the run. The conditions are evaluated on the client from
  plain reads of each table, once before warm-up (a database that breaks one already is refused) and
  once after the drain: conditions 1 to 10 and 12 of clause 3.3.2, and three of the same kind (X1 to X3
  below). Every transaction keeps them true when it commits whole, so they need no allowance for
  undecided commits; a violation means a commit applied in part, applied twice, or was read half
  visible. This is never waived, also under `expect_faults`;
- a ledger band is broken (L1 to L3). The conditions cannot see a commit that was acknowledged and
  then lost whole, so three counters are compared with what the client was told: each must have grown
  by at least the acknowledged commits and by at most those plus the undecided ones;
- a transaction saw, while it ran, a state no interleaving of whole transactions can produce
  (`tpcc-anomalies.jsonl`): an update of a row it had just read that matched no row, a snapshot in
  which an order has fewer lines than `o_ol_cnt` or is delivered with undelivered lines, an order id
  given twice, or a Stock-Level snapshot in which `w_ytd` differs from `SUM(d_ytd)`;
- a transaction type has no commit inside the measured window.

| Condition | Rule |
|---|---|
| C1 | `w_ytd` = `SUM(d_ytd)` of the warehouse |
| C2 | `d_next_o_id - 1` = `MAX(o_id)` = `MAX(no_o_id)` of the district |
| C3 | `MAX(no_o_id) - MIN(no_o_id) + 1` = `COUNT(new_order)` of the district |
| C4 | `SUM(o_ol_cnt)` = `COUNT(order_line)` of the district |
| C5 | `o_carrier_id` is null exactly when the order has a `new_order` row |
| C6 | `o_ol_cnt` = `COUNT(order_line)` of the order, and no line without its order |
| C7 | `ol_delivery_d` is null exactly when `o_carrier_id` is null |
| C8 | `w_ytd` = `SUM(h_amount)` of the warehouse |
| C9 | `d_ytd` = `SUM(h_amount)` of the district |
| C10 | `c_balance` = `SUM(ol_amount)` of the delivered lines - `SUM(h_amount)` of the customer |
| C12 | `c_balance + c_ytd_payment` = `SUM(ol_amount)` of the delivered lines of the customer |
| X1 | `c_payment_cnt` = `COUNT(history)` of the customer |
| X2 | `c_delivery_cnt` = the customer's orders delivered since the load |
| X3 | `SUM(s_ytd)`, `SUM(s_order_cnt)`, `SUM(s_remote_cnt)` of the warehouse = the order lines added since the load that it supplied |
| L1 | `d_next_o_id` advanced by the acknowledged New-Order commits of the district |
| L2 | `w_ytd` grew by the acknowledged Payment amounts of the warehouse |
| L3 | the delivered orders of the warehouse grew by the acknowledged deliveries |

Condition 11 (`COUNT(orders) - COUNT(new_order)` = 2,100 for each district) holds only until the first
delivery, so it is not evaluated. Each check reads the tables of every warehouse; at four full-size
warehouses that is about two million rows, some of them more than once.

**Artifacts** (under `artifacts/run/`): `tpcc.json` (per transaction: executions, commits, intended
rollbacks, conflicts past the retries, undecided commits, errors, retries, mean, p50, p95, p99, max;
New-Orders per minute; every condition with its count, its violations and the first five cases),
`tpcc-anomalies.jsonl` (only when there was one), and a `Tpcc` object in `reconciliation.json`.
`scenario.json` carries the `tpcc.json` content. `summary.json` and `intervals.csv` keep their shape,
with every transaction in the write figures.

**Deviations from the specification**, beyond the missing think times:

| Where | Deviation |
|---|---|
| schema | Keys and counters are `INT64`, money is bare `NUMERIC` (`DECIMAL(12,2)` is refused), dates are `INT64` milliseconds since the Unix epoch. `history` has a string primary key `h_id` that the client makes unique. No foreign keys. |
| all writers | Counters are moved with relative updates (`SET x = x + n`), and `s_quantity` with a `CASE` in the `UPDATE`, so the conditions hold at read committed too. |
| New-Order | `d_next_o_id` is incremented first and read back, so the order id is the transaction's own. The warehouse is read before the district is written, and stock rows are taken in key order. The order lines go in as one multi-row `INSERT`. |
| Delivery | One database transaction for each district (clause 2.7.4.1 allows it), executed inline, not queued. One transaction over the ten districts almost never commits at optimistic serializable: 2 commits and 957 retries in two minutes. A `new_order` row another delivery took first restarts the district's transaction. |
| Stock-Level | `COUNT(*)` over a `SELECT DISTINCT` derived table (`COUNT(DISTINCT)` is not supported), with qualified column names in the join. It also reads `w_ytd` and `SUM(d_ytd)` for the snapshot check. The district is drawn at random. |
| terminals | A worker is bound to a warehouse, not to a district. |
| `tpcc_scale` below 1 | The NURand constant A is the largest power of two minus one that is at most a third of the range; the specified values (255, 1023, 8191) are used at the specified ranges. |

Scenarios: `tpcc-smoke.yml` (four warehouses at scale 0.1, serializable, two minutes),
`tpcc-smoke-rc.yml` (the same at read committed), `tpcc-kill.yml` (kills and a partition),
`tpcc-w4-solarium.yml` (four full-size warehouses on Solarium, ten minutes).

### Performance evidence (per-node metrics, cluster facts, comparability)

A reliability scenario asks whether the cluster stayed correct. A **capacity** scenario asks how fast
it went, and that question needs evidence a single throughput number cannot carry: which node did the
work, what was still growing when the window closed, and which build produced the figure. Every
scenario collects it by default.

**Per-node metric time series.** The workload scrapes each node's `/metrics` for the whole run and
writes `node-metrics.csv` next to the other artifacts. Counter deltas are cut to the measured window,
so seeding and warm-up are excluded, and each node keeps its own series — which is what turns "one
leader carried every write" into a readable finding. `bottleneck-report.md` gains sections for
per-node work distribution, batch density, commit path, and backlog growth. Needs the cluster's
`diagnostics: true` (the default); with diagnostics off the collection is skipped and says so.

**Cluster facts.** Each node is asked what it is running — the Kahuna, Kommander and Nixie assembly
versions it actually loaded, whether it was ready, the configuration it resolved, and where the
workload's ranges sat — into `cluster-facts.json`, reduced to one `durabilityFingerprint`. Two runs
whose fingerprints differ were not on the same build or durability settings and must not be compared.

**Load-generator headroom.** `client-resources.json` records the generator's own CPU, allocation, GC
pauses, thread-pool backlog and in-flight requirement. A generator that ran out of CPU produces a flat
curve that reads exactly like a saturated cluster. The thread-pool backlog is judged on how long it
lasted, not on its highest single one-second reading: the workload warns when the queue stayed above
100 pending items for 5 s without a break, or sat above 100 in more than 5% of samples (p95). The
peak is still reported, marked as a single sample. One spike in a two-hour soak is the normal shape of
a burst of continuations after a fault heals, and it no longer fails `require_client_headroom`.

```yaml
workload:
  node_metrics: true      # per-node time series (default true)
  metrics_interval: 5s    # scrape interval, minimum 1s
  cluster_facts: true     # versions, readiness, config, ranges (default true)
settle_seconds: 30        # wait for leadership to resolve AFTER seeding, before measuring; 0 skips
checks:
  require_client_headroom: true   # fail if the generator may have been the limiter (capacity runs)
  require_cluster_facts: true     # fail if the run cannot say which build it measured
```

Both new checks default to **false**, so an existing reliability scenario keeps its verdict. Turn them
on for a capacity run, where a client-bound number or an unattributable build makes the result
worthless.

`settle_seconds` runs after seeding rather than after startup: a node reports ready long before
leadership resolves, and seeding creates the very tables whose ranges then have to be placed. It is
best effort — an unsettled cluster still runs, with the caveat recorded in the verdict.

**Establishing a baseline.** One run is a number; a baseline is a number with a known spread, and
without the spread there is no telling a real improvement from two runs of an unchanged system. Use
`--tag` so repetitions keep their artifacts instead of overwriting each other, then aggregate:

```bash
for i in 1 2 3; do
  dotnet run --project Caraxes -- run --scenario scenarios/capacity-baseline.yml --tag r$i
done

CamusDB.Workload baseline --runs \
  runs/scenarios/capacity-baseline-r1/artifacts/run,\
  runs/scenarios/capacity-baseline-r2/artifacts/run,\
  runs/scenarios/capacity-baseline-r3/artifacts/run
```

It reports the median, the min/max spread and the coefficient of variation, refuses a set whose runs
were not the same experiment, excludes an invalid run from the statistics rather than letting it drag
the median, and names the write p99 to freeze as the latency budget. Exit 1 means no baseline was
established — fewer than three usable runs, or a spread above 10%.

**Comparing two runs.** `CamusDB.Workload compare` refuses a pair whose workload shape, client
version or build fingerprint differs, rather than reporting a meaningless ratio:

```bash
CamusDB.Workload compare \
  --baseline runs/scenarios/capacity-baseline-r2/artifacts/run \
  --candidate runs/scenarios/<later>/artifacts/run \
  --require-ratio 10.0 --require-ops 2100 --p99-budget-ms <frozen p99>
```

Exit 3 means the runs are not comparable; exit 1 means a gate failed. `scenarios/capacity-baseline.yml`
is the fault-free, fully instrumented baseline to reproduce before any tuning.

## Matrix sweeps

`caraxes matrix --matrix <yml>` runs a cartesian sweep and writes a cross-cell `matrix-report.md`:

```bash
dotnet run --project Caraxes -- matrix --matrix scenarios/matrix-resilience.yml
```

A matrix has a base `cluster`/`workload`/`checks` and an `axes` block; cells are the product of the
axes (`locking`, `nodes`, `sharding`, `parallelism`, and named `nemesis` presets). Every cell shares
one image (built once) and runs sequentially through the ordinary scenario path, so a cell behaves
exactly like a hand-written scenario. The report lines up each cell's verdict, max recovery time, and
latency inflation. Exit code is non-zero if any cell failed.

## Leader-balance test

`caraxes leader-balance --spec <cluster>` tests the Raft leader balancer directly:

```bash
dotnet run --project Caraxes -- leader-balance --spec scenarios/leader-balance.yml
```

It measures how partition leadership is spread (each node self-reports the partitions it leads via a
`LeaderLocal` flag on `GET /v1/cluster/placement`), kills the node that leads the most partitions so
its leaderships pile onto the survivors, restarts it, and watches whether the balancer moves
leadership back to the rejoined node. It passes when the rejoined node regains at least half its fair
share and the overall spread returns to near-even. With the balancer off the rejoined node stays at
zero, so this is a real test of the balancer, not just of re-election. Writes `leader-balance.md` and
a per-poll `leaders.jsonl`.

`up` regenerates the cluster's dev certificate when the SAN parameters changed (node count, subnet),
rebuilds the image, generates per-node `config.yml` + a compose file under `runs/<name>/`, starts the
fleet, and polls `GET /v1/cluster/health` until every node reports ready.

## Cluster spec

See `scenarios/*.yml`. Every knob has a default; `name` is the only required key. Notable options:
`nodes`, `partitions`, `replication_factor`, `placement_rebalancer`, `leader_balancer`, `zones`
(one per node), `locking` / `isolation` (CamusDB transaction defaults), `key_range_sharding`,
`distributed_query_execution`, `max_query_parallelism`, `subnet` (first three octets of the
cluster's /24), `camusdb_repo`, and a raw `kahuna:` passthrough for engine knobs the spec does not
model.

## Roadmap

Phased build-out (see the project plan): cluster orchestration (done) → workload integration (done)
→ nemesis fault injection + membership changes (done) → invariant workloads, verdict engine, and a
scenario matrix (done) → disk faults (`fill-disk`, `slow-disk` done; device-mapper corruption pending) →
Elle history checking (list-append done; predicate and index workloads pending).

## Complementary verifications

Caraxes tests CamusDB end to end. The layers below it have their own Jepsen suites:

- [Kahuna Jepsen](https://github.com/kahunakv/kahuna-jepsen) — Jepsen tests for Kahuna, the
  distributed key/value and locking layer under CamusDB.
- [Kommander Jepsen](https://github.com/kahunakv/kommander-jepsen) — Jepsen tests for Kommander,
  the Raft consensus library under Kahuna.

## Blog

- [A Dragon to Attack Our Own Database](https://camusdb.github.io/blog/a-dragon-to-attack-our-own-database/) — the story behind Caraxes.
