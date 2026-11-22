#!/usr/bin/env python3
"""Where a statement's round trip goes, from the workload's call to the server's handler and back.

Joins three measurements of one run over its measured window (run-meta.json):

  * summary.json            the workload's own latency of a point read (mean and p50),
  * client-round-trip.csv   the driver's round-trip profile (workload: client_round_trip_profile: true),
  * node-metrics.csv        the server's statement stage profile (node env CAMUS_QUERY_STAGE_PROFILE=1).

    tools/p3c/round-trip.py runs/scenarios/<run>
    tools/p3c/round-trip.py runs/scenarios/<run> 60 180     # a sub-window, seconds into the measured window

Every figure is a mean per operation in microseconds. The driver's `exchange` runs from the start of the stream write
to the reader receiving the last response message; the server's `stream` runs from its read loop receiving the message
to the flush of the last response message. Their difference is the connection in both directions: the driver's HTTP/2
write, the kernel, the server's HTTP/2 read and message parse, and the same on the way back.
"""
import csv
import datetime as dt
import json
import os
import sys
from collections import defaultdict

run = sys.argv[1].rstrip("/")
art = os.path.join(run, "artifacts", "run")
meta = json.load(open(os.path.join(art, "run-meta.json")))
start = dt.datetime.fromisoformat(meta["measureStartUtc"].replace("Z", "+00:00")[:26] + "+00:00")
t0 = start.timestamp() * 1000
t1 = t0 + meta["measureSeconds"] * 1000
if len(sys.argv) > 3:
    t0, t1 = t0 + float(sys.argv[2]) * 1000, t0 + float(sys.argv[3]) * 1000


def delta(points):
    points.sort()
    inside = [p for p in points if t0 <= p[0] <= t1]
    before = [p for p in points if p[0] < t0]
    if not inside:
        return 0.0
    return inside[-1][1] - (before[-1][1] if before else 0.0)


# Server: (metric, path, stage, part) -> delta, summed over nodes.
server = defaultdict(float)
series = defaultdict(list)
node_csv = os.path.join(art, "node-metrics.csv")
if os.path.exists(node_csv):
    with open(node_csv) as f:
        for row in csv.reader(f):
            if len(row) < 5 or not row[2].startswith("camus_query_profile_"):
                continue
            labels = dict(kv.split("=", 1) for kv in row[3].split(";") if "=" in kv)
            key = (row[1], row[2], labels.get("path"), labels.get("stage"), labels.get("part"))
            series[key].append((int(row[0]), float(row[4])))
for (node, metric, path, stage, part), points in series.items():
    server[(metric, path, stage, part)] += delta(points)

# Driver: (metric, kind, stage) -> delta.
client = {}
series = defaultdict(list)
client_csv = os.path.join(art, "client-round-trip.csv")
if os.path.exists(client_csv):
    with open(client_csv) as f:
        for row in csv.DictReader(f):
            series[(row["metric"], row["kind"], row["stage"])].append((int(row["unix_ms"]), float(row["value"])))
for key, points in series.items():
    client[key] = delta(points)

summary = json.load(open(os.path.join(art, "summary.json")))


def s_ms(path, stage):
    n = server.get(("camus_query_profile_queries_total", path, None, None), 0)
    return server.get(("camus_query_profile_time_milliseconds_total", path, stage, "total"), 0) / n if n else 0.0


def c_ms(kind, stage):
    n = client.get(("ops", kind, ""), 0)
    return client.get(("time_ms", kind, stage), 0) / n if n else 0.0


def line(indent, name, ms, note=""):
    print(f"  {'  ' * indent}{name:<{34 - 2 * indent}} {ms * 1000:8.0f} us  {note}")


window_s = (t1 - t0) / 1000
print(f"run {os.path.basename(run)}  window {window_s:.0f} s from "
      f"{dt.datetime.fromtimestamp(t0 / 1000, dt.timezone.utc).isoformat(timespec='seconds')}")
print(f"  {summary.get('AchievedOpsPerSec', 0):,.0f} ops/s; workload point read p50 "
      f"{summary['ReadLatency']['P50'] * 1000:.0f} us, mean {summary['ReadLatency'].get('Mean', 0) * 1000:.0f} us")

SERVER_STAGES = ["frame_wait", "admit", "chain_wait", "slot_wait", "request", "writer_queue", "writer_write", "writer_flush"]

for kind, path, label in (("query", "autocommit", "point read (autocommit query)"), ("query_txn", "txn", "query in a transaction")):
    n_client = client.get(("ops", kind, ""), 0)
    n_server = server.get(("camus_query_profile_queries_total", path, None, None), 0)
    if not n_client and not n_server:
        continue

    print(f"\n{label}: driver {n_client:,.0f} ops ({n_client / window_s:,.0f}/s), server {n_server:,.0f} profiled")
    queue, exchange, send, resume = (c_ms(kind, s) for s in ("queue", "exchange", "send", "resume"))
    batcher = queue + exchange + resume
    stream = s_ms(path, "stream")
    request = s_ms(path, "request")
    workload = summary["ReadLatency"].get("Mean", 0) if kind == "query" else 0.0

    if workload:
        line(0, "workload operation", workload, "(mean of the whole read in the generator)")
        line(1, "above the batcher", workload - batcher, "(command, request build, result decode, generator)")
    line(1, "driver queue", queue, "(handed to the batcher -> stream write starts)")
    line(1, "exchange", exchange, "(stream write starts -> last response message read)")
    line(2, "of it: the stream write", send, "(inside the exchange)")
    line(2, "connection, both directions", exchange - stream, "(exchange minus the server's span)")
    line(2, "server span on the stream", stream, "(read loop received -> response flushed)")
    known = 0.0
    for stage in SERVER_STAGES:
        v = s_ms(path, stage)
        known += v
        if v or stage == "request":
            line(3, stage + (" (the handler)" if stage == "request" else ""), v)
    line(3, "(not in a stage)", stream - known)
    line(1, "resume", resume, "(last response message read -> caller's continuation runs)")

    total = workload if workload else batcher
    outside = total - request
    print(f"  outside the handler: {outside * 1000:.0f} us of {total * 1000:.0f} us "
          f"({'workload' if workload else 'batcher'} total minus the handler)")
    parts = [("above the batcher", workload - batcher if workload else 0.0), ("driver queue", queue),
             ("connection, both directions", exchange - stream), ("resume", resume),
             ("server before the handler", sum(s_ms(path, s) for s in ("frame_wait", "admit", "chain_wait", "slot_wait"))),
             ("server after the handler", sum(s_ms(path, s) for s in ("writer_queue", "writer_write", "writer_flush")))]
    for name, v in sorted(parts, key=lambda p: -p[1]):
        if outside > 0:
            print(f"    {name:<30} {v * 1000:7.0f} us  {100 * v / outside:5.1f}%")

others = [k for k in ("non_query", "start", "commit", "rollback") if client.get(("ops", k, ""), 0)]
if others:
    print("\nother kinds, driver side only (mean us per operation):")
    print(f"  {'kind':<10} {'ops/s':>8} {'queue':>8} {'exchange':>9} {'send':>7} {'resume':>7}")
    for k in others:
        n = client[("ops", k, "")]
        print(f"  {k:<10} {n / window_s:8,.0f} {c_ms(k, 'queue') * 1000:8.0f} {c_ms(k, 'exchange') * 1000:9.0f} "
              f"{c_ms(k, 'send') * 1000:7.0f} {c_ms(k, 'resume') * 1000:7.0f}")
