# Clock skew

[Back to the README](../README.md). Terms: [glossary](glossary.md). Schedules and targets: [Faults](faults.md).

The `clock-skew` fault moves the wall clock of one node. The heal moves the clock back to real time.

| Key | Default | Meaning |
|---|---|---|
| `offset_ms` | `10000` | The offset in milliseconds. A positive value moves the clock ahead; a negative value moves it back. The limit is ±12 hours. |

The fault needs `clock_skew: true` on the cluster:

```yaml
cluster:
  clock_skew: true
nemesis:
  events:
    - { at: 15s, fault: clock-skew, target: camus1, duration: 20s, offset_ms: 10000 }   # 10 s ahead
    - { at: 45s, fault: clock-skew, target: camus2, duration: 20s, offset_ms: -2000 }   # 2 s back
```

## How it works

All containers use the clock of the host kernel, so Caraxes cannot set the clock of one container. Instead:

1. With `clock_skew: true`, Caraxes adds a small library (`tools/clockskew/skew.c`) to the node image. The new image
   is `<image>-clockskew`.
2. Each node loads the library with `LD_PRELOAD`.
3. The library adds the offset in the file `/tmp/caraxes-skew` of the node to `CLOCK_REALTIME`, `gettimeofday`, and
   `time`. It does not change the monotonic clock, sleeps, or timers.
4. After each injection, Caraxes measures the offset of the node. The fault fails if the library is not active.

`docker exec <node> date` shows the moved time of a node.

Caraxes does not use libfaketime: with .NET 10, it made `Thread.Sleep` and timed waits return at once.

## What the fault reaches

Only the wall clock moves. Thus, the fault affects the CamusDB HLC and the timeouts that use it. It does not affect
Raft, because Raft elections and leases use the monotonic clock.

The HLC takes the highest time that it receives from other nodes, and it stores a minimum value for each partition.
Thus, a forward move on one node moves the HLC of the whole cluster forward, and the HLC stays there after the heal.

| Offset | What it reaches | Scenario |
|---|---|---|
| ±2 s | No limit in this table. This is the control scenario. | `append-clock-skew-small.yml` |
| More than 5 s ahead | The snapshot clock limit. | `append-clock-jump.yml` |
| More than 15 s ahead | The expiry of write intents and locks. | `append-clock-jump-locks.yml` |
| Minutes ahead | The liveness check of the nodes and the 30 s schema lease. | `append-clock-jump-liveness.yml` |

A node whose clock is earlier than the start date (`notBefore`) of the development certificate refuses the certificates
of its peers. For this reason, the CamusDB script `docker/certs/generate.sh` sets the start date one day in the past.
