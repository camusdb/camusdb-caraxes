#!/usr/bin/env bash
# CPU trace and allocation trace of the node that runs the background ANALYZE scans, under scenarios/analyze-trace-w8.yml.
#
#   TOOL=<dir holding dotnet-trace.dll> TAG=t1 tools/p3c/analyze-trace.sh
#
# Output: runs/scenarios/analyze-trace-w8-<tag>/diagnostics/{cpu,alloc}-<node>.nettrace (read with tools/traceattr); driver
# log runs/analyze-trace-driver-<tag>.log. A trace runs under `timeout`, because a session can stall under load.
set -u
cd ~/camusdb-caraxes || exit 1
tag=${TAG:?set TAG}; tool=${TOOL:?set TOOL to the directory holding dotnet-trace.dll}
scenario=analyze-trace-w8; cluster=antrace
log=runs/analyze-trace-driver-$tag.log; out=runs/scenarios/$scenario-$tag/diagnostics
note() { echo "$(date -Is) $*" >> "$log"; }
dotnet run --no-build -c Release --project Caraxes -- run --scenario scenarios/$scenario.yml --tag "$tag" --skip-build >> "$log" 2>&1 &
rpid=$!
until grep -q '==> running workload' "$log"; do
  kill -0 "$rpid" 2>/dev/null || { note "run exited before the workload started"; exit 1; }
  sleep 2
done
sleep 75
mkdir -p "$out"
# The sweeping node is the one that logged the latest finished scan.
node=$(for n in camus1 camus2 camus3; do docker logs "$cluster-$n" 2>&1 | grep 'Auto-analyzed table' | tail -1 | sed "s/^/$n /"; done | sort -k2,3 | tail -1 | cut -d' ' -f1)
[ -n "$node" ] || { note "no finished scan in any node log"; wait "$rpid"; exit 1; }
note "sweeping node: $node"
docker exec "$cluster-$node" mkdir -p /diag && docker cp "$tool/." "$cluster-$node:/diag/" >> "$log" 2>&1
for pair in "cpu dotnet-sampled-thread-time,dotnet-common" "alloc gc-verbose"; do
  set -- $pair
  note "trace $1 start"
  timeout -k 10 150 docker exec -e DOTNET_ROLL_FORWARD=Major "$cluster-$node" dotnet /diag/dotnet-trace.dll collect -p 1 \
    --duration 00:00:01:00 --profile "$2" -o "/diag/$1.nettrace" < /dev/null >> "$log" 2>&1
  note "trace $1 end exit=$?"
  docker cp "$cluster-$node:/diag/$1.nettrace" "$out/$1-$node.nettrace" >> "$log" 2>&1
  sleep 5
done
note "sweeping node after the traces: $(for n in camus1 camus2 camus3; do docker logs "$cluster-$n" 2>&1 | grep 'Auto-analyzed table' | tail -1 | sed "s/^/$n /"; done | sort -k2,3 | tail -1 | cut -d' ' -f1)"
wait "$rpid"; note "run exit=$?"
