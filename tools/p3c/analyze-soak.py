#!/usr/bin/env python3
"""Report what background ANALYZE cost and did in an analyze-* run.

  analyze-soak.py <runDir> [--block 150] [--guard 30]

The scenario changes auto_analyze_enabled with `sql` events. This script cuts the measured window at those changes, cuts
each part again into blocks of --block seconds, and drops --guard seconds after each change, because a scan that started
before the change runs to its end. Then it compares the blocks with collection on with the blocks with collection off.

Sources: timeline.jsonl (the setting changes), intervals.csv (one line for each second), node-metrics.csv (5-second
series), node-log-*.txt ("Auto-analyzed table", the line of a finished scan). A server that has the camus.auto_analyze.*
metrics also reports how each scan ended; on an older one a cancelled scan leaves no trace but the rows it read.

Rows read by scans come from camus_kv_scan_entries_total{family=row}, which counts a scan when it ends or is abandoned.
Rows of scans that did not finish = rows read - (finished scans x rows of the table). This needs a workload with no row
scans of its own (bank); the "off" blocks show whether that holds.
"""
import argparse, csv, glob, json, os, re, statistics as st
from collections import defaultdict
from datetime import datetime, timezone


def ts(text):
    return datetime.fromisoformat(text.replace("Z", "+00:00")).timestamp()


def read_changes(run, accept_unknown):
    changes = []
    for line in open(os.path.join(run, "timeline.jsonl"), encoding="utf-8-sig"):
        e = json.loads(line)
        if e.get("phase") != "inject" or e.get("kind") != "sql":
            continue
        m = re.search(r"auto_analyze_enabled\s*=\s*(true|false)", e.get("detail") or "")
        if not m:
            continue
        # "Outcome unknown" is not "not applied": the change can commit after the server gave up on it.
        unknown = "ProposalOutcomeUnknown" in e["detail"]
        if not e["detail"].startswith("ok") and not (unknown and accept_unknown):
            raise SystemExit(f"a setting change failed, so the blocks are not what they say: {e['detail']}")
        changes.append((ts(e["ts"]), m.group(1) == "true"))
    if not changes:
        raise SystemExit("timeline.jsonl has no change of auto_analyze_enabled")
    return sorted(changes)


def make_blocks(changes, start, end, size, guard):
    state = True  # the scenarios start with collection on
    edges = []
    for t, on in changes:
        if t <= start:
            state = on
        elif t < end:
            edges.append((t, on))
    parts, at = [], start
    # A change lands a moment after its schedule; one within the guard of the start sets the state of the first part.
    for t, on in edges:
        if t - at > guard:
            parts.append((at, t, state))
            at = t
        else:
            at = t
        state = on
    parts.append((at, end, state))

    blocks = []
    for a, b, on in parts:
        n = max(1, round((b - a) / size))
        step = (b - a) / n
        for i in range(n):
            lo = a + i * step + (guard if i == 0 else 0)
            hi = a + (i + 1) * step
            if hi - lo >= 10:
                blocks.append({"lo": lo, "hi": hi, "on": on})
    return blocks


def with_zero(points):
    """A counter has no series until its first increment, so it was 0 before its first sample."""
    first = min(points)
    return [(first - 5, 0.0)] + sorted(points.items())


def load_counters(art):
    """metric key -> node -> sorted [(t, value)], summed over the labels that do not matter."""
    want = {
        "dotnet_process_cpu_time_seconds_total": "cpu",
        "dotnet_gc_heap_total_allocated_bytes_total": "alloc",
        "dotnet_gc_pause_time_seconds_total": "gcpause",
        "camus_kv_scan_entries_total": "rows",
        "camus_auto_analyze_slowed_time_milliseconds_total": "slowed",
        "camus_auto_analyze_read_retries_total": "retries",
    }
    by_outcome_names = {"camus_auto_analyze_scans_total": "scans", "camus_auto_analyze_rows_total": "scanrows"}
    outcomes = defaultdict(lambda: defaultdict(lambda: defaultdict(lambda: defaultdict(float))))
    acc = defaultdict(lambda: defaultdict(lambda: defaultdict(float)))
    with open(os.path.join(art, "node-metrics.csv"), encoding="utf-8-sig", newline="") as f:
        for r in csv.reader(f):
            if len(r) < 5:
                continue
            if r[2] in by_outcome_names:
                m = re.search(r"outcome=([a-z_]+)", r[3])
                if m:
                    outcomes[by_outcome_names[r[2]]][m.group(1)][r[1]][int(r[0]) / 1000] += float(r[4])
                continue
            if r[2] not in want:
                continue
            if r[2] == "camus_kv_scan_entries_total" and "family=row" not in r[3]:
                continue
            acc[want[r[2]]][r[1]][int(r[0]) / 1000] += float(r[4])
    result = {k: {n: sorted(p.items()) for n, p in nodes.items()} for k, nodes in acc.items()}
    for key, by_outcome in outcomes.items():
        result[key] = {o: {n: with_zero(p) for n, p in nodes.items()} for o, nodes in by_outcome.items()}
    for key in ("slowed", "retries"):
        if key in result:
            result[key] = {n: with_zero(dict(p)) for n, p in result[key].items()}
    return result


def value_at(points, t):
    """Linear interpolation, so a block edge between two samples does not move a sample's worth of work."""
    prev = None
    for pt, pv in points:
        if pt >= t:
            if prev is None or pt == prev[0]:
                return pv
            return prev[1] + (pv - prev[1]) * (t - prev[0]) / (pt - prev[0])
        prev = (pt, pv)
    return prev[1] if prev else 0.0


def delta(counters, key, lo, hi, node=None):
    total = 0.0
    for n, points in counters.get(key, {}).items():
        if node is None or n == node:
            total += value_at(points, hi) - value_at(points, lo)
    return total


def read_finished(art):
    done = []
    for path in sorted(glob.glob(os.path.join(art, "node-log-*.txt"))):
        node = re.search(r"node-log-(.+)\.txt", path).group(1)
        for line in open(path, errors="replace"):
            m = re.search(r"Auto-analyzed table (\S+) in database", line)
            if m:
                t = datetime.strptime(line[:19], "%Y-%m-%d %H:%M:%S").replace(tzinfo=timezone.utc).timestamp()
                done.append((t, node, m.group(1)))
    return sorted(done)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("run")
    ap.add_argument("--block", type=float, default=150)
    ap.add_argument("--guard", type=float, default=30)
    ap.add_argument("--accept-unknown", action="store_true",
                    help="count a change refused with ProposalOutcomeUnknown as applied; first check in the node logs that "
                         "scans started or stopped within --guard seconds of it")
    a = ap.parse_args()

    art = os.path.join(a.run, "artifacts", "run")
    meta = json.load(open(os.path.join(art, "run-meta.json")))
    manifest = json.load(open(os.path.join(art, "manifest.json")))
    start = ts(meta["measureStartUtc"])
    end = start + meta["measureSeconds"]
    kind = str(manifest.get("Workload") or manifest.get("WorkloadKind") or "").lower()
    table_rows = int(manifest["Rows"])

    blocks = make_blocks(read_changes(a.run, a.accept_unknown), start, end, a.block, a.guard)
    seconds = list(csv.DictReader(open(os.path.join(art, "intervals.csv"), encoding="utf-8-sig")))
    counters = load_counters(art)
    finished = read_finished(art)
    nodes = sorted(counters.get("cpu", {}))

    for b in blocks:
        rows = [s for s in seconds if b["lo"] <= start + int(s["second"]) < b["hi"]]
        span = b["hi"] - b["lo"]
        med = lambda k: st.median(float(s[k]) for s in rows)
        b["ops"] = st.mean(float(s["completed"]) for s in rows)
        for k in ("read_p50_ms", "read_p99_ms", "write_p50_ms", "write_p99_ms"):
            b[k] = med(k)
        b["cpu"] = delta(counters, "cpu", b["lo"], b["hi"]) / span
        b["alloc"] = delta(counters, "alloc", b["lo"], b["hi"]) / span / 1e6
        b["gcpause"] = delta(counters, "gcpause", b["lo"], b["hi"]) / span * 1000
        b["rows"] = delta(counters, "rows", b["lo"], b["hi"])
        b["done"] = sum(1 for t, _, _ in finished if b["lo"] <= t < b["hi"])

    print(f"# {os.path.basename(os.path.normpath(a.run))}: {table_rows:,} rows, {manifest.get('Workers')} workers {kind}\n")
    print("Latencies are the median over the seconds of a block of that second's percentile. CPU, allocation and GC pause are sums over the nodes.\n")
    print("| block | collection | s | ops/s | read p50 | read p99 | write p50 | write p99 | CPU cores | alloc MB/s | GC pause ms/s | M rows read | scans done |")
    print("|---|---|---|---|---|---|---|---|---|---|---|---|---|")
    for i, b in enumerate(blocks, 1):
        print(f"| {i} | {'on' if b['on'] else 'off'} | {b['hi'] - b['lo']:.0f} | {b['ops']:.1f} | {b['read_p50_ms']:.2f} | {b['read_p99_ms']:.2f} "
              f"| {b['write_p50_ms']:.2f} | {b['write_p99_ms']:.2f} | {b['cpu']:.2f} | {b['alloc']:.0f} | {b['gcpause']:.1f} | {b['rows'] / 1e6:.2f} | {b['done']} |")

    on = [b for b in blocks if b["on"]]
    off = [b for b in blocks if not b["on"]]
    if not on or not off:
        print("\nOne side has no block: nothing to compare.")
        return

    print("\n| metric | off | on | change | spread off | spread on |")
    print("|---|---|---|---|---|---|")
    for key, name in [("ops", "ops/s"), ("read_p50_ms", "read p50 ms"), ("read_p99_ms", "read p99 ms"), ("write_p50_ms", "write p50 ms"),
                      ("write_p99_ms", "write p99 ms"), ("cpu", "CPU cores"), ("alloc", "alloc MB/s"), ("gcpause", "GC pause ms/s")]:
        x, y = [b[key] for b in off], [b[key] for b in on]
        mx, my = st.mean(x), st.mean(y)
        pct = f"{(my / mx - 1) * 100:+.1f}%" if mx else "n/a"
        print(f"| {name} | {mx:.2f} | {my:.2f} | {pct} | {min(x):.2f} to {max(x):.2f} | {min(y):.2f} to {max(y):.2f} |")
    print("\nA change that is smaller than the spread of the blocks of one side is not a result.")

    # Unit cost: the work of the "on" blocks above what the "off" blocks spent for each operation, for each million rows read.
    off_ops = st.mean(b["ops"] for b in off)
    read = sum(b["rows"] for b in on)
    on_s = sum(b["hi"] - b["lo"] for b in on)
    print("\n## Scans\n")
    print(f"- Rows read by row scans: {read:,.0f} in {on_s:.0f} s with collection on ({read / on_s:,.0f} rows/s), "
          f"{sum(b['rows'] for b in off):,.0f} with collection off.")
    if read > 0 and off_ops > 0:
        for key, name, scale in [("cpu", "CPU seconds", 1), ("alloc", "MB allocated", 1)]:
            per_op = st.mean(b[key] for b in off) / off_ops
            extra = sum((b[key] - per_op * b["ops"]) * (b["hi"] - b["lo"]) for b in on)
            print(f"- {name} for each million rows read, above the foreground cost for each operation: {extra / (read / 1e6) * scale:,.1f}")
    ended = [f for f in finished if any(b["on"] and b["lo"] <= f[0] < b["hi"] for b in blocks)]
    per_table = defaultdict(int)
    for _, _, table in ended:
        per_table[table] += 1
    print(f"- Scans that finished with collection on: {len(ended)} " + (f"({', '.join(f'{t} {n}' for t, n in sorted(per_table.items()))})" if ended else ""))
    if kind in ("bank", "accounts", "fanout", ""):
        wasted = read - len(ended) * table_rows
        print(f"- Rows read for scans that did not finish (or that cross a block edge): {max(0, wasted):,.0f} ({max(0, wasted) / read * 100 if read else 0:.0f}% of the rows read)")
    print("- CPU cores by node, off and on: " + "; ".join(
        f"{n} {st.mean(delta(counters, 'cpu', b['lo'], b['hi'], n) / (b['hi'] - b['lo']) for b in off):.2f} and "
        f"{st.mean(delta(counters, 'cpu', b['lo'], b['hi'], n) / (b['hi'] - b['lo']) for b in on):.2f}" for n in nodes))
    if counters.get("scans"):
        # Servers that report how each scan ended. The counters hold the whole window, the "off" blocks too.
        parts = []
        for outcome in sorted(counters["scans"]):
            n = sum(value_at(p, end) - value_at(p, start) for p in counters["scans"][outcome].values())
            r = sum(value_at(p, end) - value_at(p, start) for p in counters["scanrows"].get(outcome, {}).values())
            if n > 0.5:
                parts.append(f"{outcome} {n:.0f} ({r:,.0f} rows)")
        print("- Scans that ended in the whole window, by outcome: " + (", ".join(parts) or "none"))
        print(f"- Time that scans ran slowed by load: {delta(counters, 'slowed', start, end) / 1000:,.0f} s")
        if "retries" in counters:
            print(f"- Reads that scans repeated after a page the store could not serve: {delta(counters, 'retries', start, end):,.0f}")
    where = defaultdict(int)
    for t, node, _ in finished:
        if start <= t < end:
            where[node] += 1
    print("- Finished scans in the whole window by sweeping node: " + (", ".join(f"{n} {c}" for n, c in sorted(where.items())) or "none"))


if __name__ == "__main__":
    main()
