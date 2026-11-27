#!/usr/bin/env python3
"""Commit shape per three-node arm: ops/s, entries per commit by stage, merged settles, apply cost on the leader and on
the followers, commit call, GC pause and CPU per node role.
  n3-shape-read.py <tag>            every run directory runs/scenarios/*-<tag>
  n3-shape-read.py <runDir> ...     the named run directories (names under runs/scenarios)"""
import csv, json, os, re, sys, glob
from collections import defaultdict
from datetime import datetime
base = os.path.expanduser("~/camusdb-caraxes/runs/scenarios")
names = sys.argv[1:]
if len(names) == 1 and not os.path.isdir(os.path.join(base, names[0])):
    names = sorted(os.path.basename(p) for p in glob.glob(os.path.join(base, "*-" + names[0])) if os.path.isdir(p))
pat = re.compile(r"stage_entries|settles_merged|settle_runs|guard_fallback|kv_apply|write_admitted|materialization_intent_missing|camus_request_duration_milliseconds_(count|sum)|dotnet_process_cpu_time|dotnet_gc_pause|dotnet_gc_collections|kahuna_kv_write_batch_items_(count|sum)")
hdr = f"{'arm':22s} {'ops/s':>7s} {'commits':>7s} {'ldr':>6s} {'1ph':>5s} {'settle':>6s} {'other':>5s} {'ent/c':>5s} {'merged':>6s} {'adm/c':>5s} {'ent/b':>5s} {'apl L':>6s} {'apl F':>6s} {'commit':>6s} {'UPDATE':>6s} {'SELECT':>6s} {'GC L%':>5s} {'GC F%':>5s} {'cpu L':>6s} {'cpu F':>6s} {'cpu all':>7s} {'miss':>4s} {'fb':>3s} {'fail':>4s} {'ok':>5s}"
print(hdr)
for name in names:
    art = os.path.join(base, name, "artifacts", "run") + "/"
    if not os.path.exists(art + "summary.json"): print(f"{name:22s} (no summary)"); continue
    meta = json.load(open(art + "run-meta.json")); s = json.load(open(art + "summary.json")); rec = json.load(open(art + "reconciliation.json"))
    t0 = datetime.fromisoformat(meta["measureStartUtc"][:26].rstrip("Z") + "+00:00").timestamp() * 1000; secs = meta["measureSeconds"]; t1 = t0 + secs * 1000
    first, last = {}, {}
    for row in csv.reader(open(art + "node-metrics.csv", encoding="utf-8-sig", newline="")):
        if len(row) < 5 or not pat.search(row[2]): continue
        try: t = int(row[0]); v = float(row[4])
        except ValueError: continue
        k = (row[1], row[2], re.sub(r"otel_scope_(name|version)=[^;]*;?", "", row[3]).strip(";"))
        if t <= t0: first[k] = v
        if t <= t1: last[k] = v
    d = {k: (last[k] - first.get(k, 0)) / secs for k in last}
    nodes = sorted({k[0] for k in d})
    def g(m, tag="", node=None): return sum(v for k, v in d.items() if k[1] == m and tag in k[2] and (node is None or k[0] == node))
    def h(m, pred, node=None):
        n = sum(v for k, v in d.items() if k[1] == m + "_count" and pred(k[2]) and (node is None or k[0] == node))
        x = sum(v for k, v in d.items() if k[1] == m + "_sum" and pred(k[2]) and (node is None or k[0] == node))
        return n, (x / n if n else 0.0)
    hd = lambda op: h("camus_request_duration_milliseconds", lambda t: f"operation={op};" in t and "outcome=ok" in t)
    se = "kahuna_kv_write_stage_entries_total"; ae = "kahuna_kv_apply_entries_total"; am = "kahuna_kv_apply_ms_milliseconds_total"
    leader = max(nodes, key=lambda n: g(se, "", n)) if nodes else "?"
    followers = [n for n in nodes if n != leader]
    commits = hd("commit")[0]; c = commits or 1
    one = g(se, "stage=one_phase"); st = g(se, "stage=settle"); tot = g(se); oth = tot - one - st
    bi = h("kahuna_kv_write_batch_items", lambda t: True, leader)
    ops = s["AchievedOpsPerSec"]
    cpu = lambda n: g("dotnet_process_cpu_time_seconds_total", "", n); gc = lambda n: g("dotnet_gc_pause_time_seconds_total", "", n)
    fmean = lambda f: (sum(f(n) for n in followers) / len(followers)) if followers else 0.0
    print(f"{name[:22]:22s} {ops:7.0f} {commits:7.0f} {leader:>6s} {one / c:5.2f} {st / c:6.2f} {oth / c:5.2f} {tot / c:5.2f} {g('kahuna_kv_write_settles_merged_total') / c:6.2f} {g('kahuna_kv_write_admitted_total') / c:5.2f} {bi[1]:5.1f} {1000 * g(am, '', leader) / c:6.1f} {1000 * fmean(lambda n: g(am, '', n)) / c:6.1f} {hd('commit')[1]:6.3f} {hd('non_query')[1]:6.3f} {hd('query')[1]:6.3f} {100 * gc(leader):5.1f} {100 * fmean(gc):5.1f} {1e6 * cpu(leader) / ops:6.0f} {1e6 * fmean(cpu) / ops:6.0f} {1e6 * sum(cpu(n) for n in nodes) / ops:7.0f} {g('kahuna_kv_materialization_intent_missing_total') * secs:4.0f} {g('kahuna_durable_tx_one_phase_bundle_guard_fallbacks_total') * secs:3.0f} {s['Failed']:4d} {str(rec.get('Passed', rec.get('passed', '?'))):>5s}")
