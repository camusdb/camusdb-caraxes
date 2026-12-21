#!/usr/bin/env bash
# Lock-contention traces of all three nodes under the tmpfs bank load. Runs a tmpfs scenario on its existing image
# (--skip-build) and, inside the measured window, takes two 60 s EventPipe traces of every node at once with only the
# runtime's Contention keyword (Microsoft-Windows-DotNETRuntime:0x4000:4): one ContentionStart/Stop pair with a stack
# per contended Monitor / Lock acquisition, the events dotnet_monitor_lock_contentions_total counts. That keyword is
# cheap next to dotnet-sampled-thread-time (no runtime suspension per sample), so the load runs nearly unperturbed.
# The tool is dotnet-trace's platform-agnostic net8.0 build run under DOTNET_ROLL_FORWARD=Major against PID 1, as
# leader-trace.sh does. Each node's /metrics is scraped before and after each trace, to check the event count against
# the counter and to take ops from the run's intervals.csv over the same wall-clock window.
#
#   TOOL=<dir holding dotnet-trace.dll> SCENARIO=h8ac8-tmpfs CLUSTER=h8ac8tmpfs TAG=ctr1 tools/p3c/contention-trace.sh
#
# Output: runs/scenarios/<scenario>-<tag>/diagnostics/w{1,2}-camusN.nettrace, metrics-w{1,2}-camusN-{before,after}.txt and
# windows.csv (label,start_unix_s,end_unix_s); the driver log is runs/contention-trace-driver-<scenario>-<tag>.log, with
# each node's dotnet-trace output in <log>.camusN. A rerun with the same scenario and tag appends to the same log.
# Read them with:  dotnet run -c Release --project tools/lockattr -- <dir>/w1-camus*.nettrace --ops <ops in window>
#
# Optional: EXTRA="--profile dotnet-sampled-thread-time" adds per-thread stack samples to the same session, so
# `lockattr --holders <frame> --min-ms N` can name the thread that held each long wait (it suspends the runtime per
# sample and slows the traced nodes, so read such a run for who, not how fast); DURATION=dd:hh:mm:ss sets the window
# length (default 00:00:01:00); SECOND_AT=0 skips the second window.
set -u
cd ~/camusdb-caraxes || exit 1
tag=${TAG:-ctr1}
tool=${TOOL:?set TOOL to the directory holding dotnet-trace.dll}
scenario=${SCENARIO:-h8ac8-tmpfs}
cluster=${CLUSTER:-h8ac8tmpfs}
first_at=${FIRST_AT:-300}    # seconds after the workload starts (warm-up is 180 s): 2 min into the measured window
second_at=${SECOND_AT:-840}  # 11 min into the measured window; 0 = no second window
extra=${EXTRA:-}
duration=${DURATION:-00:00:01:00}
log=~/camusdb-caraxes/runs/contention-trace-driver-$scenario-$tag.log
out=~/camusdb-caraxes/runs/scenarios/$scenario-$tag/diagnostics
note() { echo "$(date -Is) $*" >> "$log"; }
port() { echo $((15094 + ${1#camus})); }
scrape() { curl -s --max-time 10 "http://localhost:$(port "$1")/metrics" > "$out/metrics-$2-$1-$3.txt"; }
window() { # $1 = label
  local n pids=()
  for n in camus1 camus2 camus3; do scrape "$n" "$1" before; done
  local t0; t0=$(date +%s.%N)
  note "window $1 start"
  for n in camus1 camus2 camus3; do
    docker exec -e DOTNET_ROLL_FORWARD=Major "$cluster-$n" dotnet /diag/dotnet-trace.dll collect -p 1 --duration "$duration" \
      --providers Microsoft-Windows-DotNETRuntime:0x4000:4 $extra -o "/diag/$1-$n.nettrace" < /dev/null >> "$log.$n" 2>&1 &
    pids+=($!)
  done
  local rc=0; for p in "${pids[@]}"; do wait "$p" || rc=$?; done
  local t1; t1=$(date +%s.%N)
  note "window $1 end rc=$rc"
  for n in camus1 camus2 camus3; do
    scrape "$n" "$1" after
    docker cp "$cluster-$n:/diag/$1-$n.nettrace" "$out/" >> "$log" 2>&1
    docker exec "$cluster-$n" rm -f "/diag/$1-$n.nettrace"
  done
  echo "$1,$t0,$t1" >> "$out/windows.csv"
}

note "=== START contention-trace scenario=$scenario tag=$tag extra=[$extra] duration=$duration ==="
from=$(wc -l < "$log")  # this run's START line: an earlier run's lines above it must not match the waits below
dotnet run --project Caraxes -c Release -- run --scenario "scenarios/$scenario.yml" --tag "$tag" --skip-build >> "$log" 2>&1 &
rpid=$!
until tail -n +"$from" "$log" | grep -q '==> running workload'; do
  kill -0 "$rpid" 2>/dev/null || { note "run exited before the workload started"; exit 1; }
  sleep 2
done
t_start=$(date +%s)
note "workload started"
mkdir -p "$out"; echo "label,start_unix_s,end_unix_s" > "$out/windows.csv"
copied=1
for n in camus1 camus2 camus3; do
  { docker exec "$cluster-$n" mkdir -p /diag && docker cp "$tool/." "$cluster-$n:/diag/"; } >> "$log" 2>&1 || copied=0
done
if [ "$copied" -eq 1 ]; then
  note "tool copied into the three nodes"
  sleep $(( first_at - ($(date +%s) - t_start) ))
  window w1
  if [ "$second_at" -gt 0 ]; then
    sleep $(( second_at - ($(date +%s) - t_start) ))
    window w2
  fi
  note "traces done; waiting for the run"
else
  note "copying the tool into a node failed: no traces; waiting for the run"
fi
wait "$rpid"
note "=== END contention-trace exit=$? ==="
