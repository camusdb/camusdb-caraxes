#!/usr/bin/env bash
# Three-node commit-shape round: four arms (flags off, merged settles, bundle entry, both), two runs each, the second
# round in reverse order. The first arm builds the image from ~/camusdb; the rest reuse it.
#   tools/p3c/n3-shape.sh <tag>
set -u
cd ~/camusdb-caraxes || exit 1
tag=${1:?tag}
log=~/camusdb-caraxes/runs/run-arms-driver-$tag.log
p=k1190-n3-w128
echo "$(date -Is) build arm $p-ctl-a start" >> "$log"
dotnet run --project Caraxes -c Release -- run --scenario "scenarios/$p-ctl-a.yml" --tag "$tag" >> "$log" 2>&1
echo "$(date -Is) build arm $p-ctl-a end exit=$?" >> "$log"
SCENS="$p-ms-a $p-be-a $p-mb-a $p-mb-b $p-be-b $p-ms-b $p-ctl-b" TAG=$tag tools/p3c/run-arms.sh
grep -E 'arm .* (start|end)|verdict|PASS|FAIL' "$log" | tail -40
