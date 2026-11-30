#!/usr/bin/env bash
# PostgreSQL driven by a .NET client (Npgsql), beside tools/pgbench-bank: the same server container (data on tmpfs,
# no CPU cap), the same table and 50/50 mix of point reads and serializable transfers, closed loop, one connection
# per worker, and the generator in a second container on the private Docker network.
#
#   tools/pgnet-bank/run.sh <out_dir> <warmup_s> <measure_s> <workers> [<workers> ...]
#
# The generator (client/Program.cs, published to client-bin) seeds the table, runs a discarded warm-up and the
# measured window, reads its own CPU and the server container's CPU (cgroup cpu.stat, mounted read-only) at the
# edges of the window, and checks the bank invariants. Output: <out_dir>/w<workers>/summary.json.
# Env: PG_IMAGE (postgres:18), PG_MEMORY (8g), PG_TMPFS (6g), PG_SHARED_BUFFERS (2GB), NET_IMAGE (dotnet runtime 10).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=$(realpath -m "$1"); warm=$2; meas=$3; shift 3
img=${PG_IMAGE:-postgres:18}; mem=${PG_MEMORY:-8g}; tmpfs=${PG_TMPFS:-6g}; sb=${PG_SHARED_BUFFERS:-2GB}
netimg=${NET_IMAGE:-mcr.microsoft.com/dotnet/runtime:10.0}
net=pgbank; srv=pgbank-server; cli=pgnet-client
mkdir -p "$out"
cleanup() { docker rm -f "$srv" "$cli" >/dev/null 2>&1 || true; }
trap cleanup EXIT
docker network inspect "$net" >/dev/null 2>&1 || docker network create "$net" >/dev/null

for w in "$@"; do
  d="$out/w$w"; rm -rf "$d"; mkdir -p "$d"
  until awk '{exit !($1 < 2)}' /proc/loadavg; do sleep 5; done
  echo "$(date +%T) w=$w: ambient load $(cut -d' ' -f1 /proc/loadavg)"
  cleanup
  docker run -d --name "$srv" --network "$net" --memory "$mem" --shm-size 1g --tmpfs "/pgdata:rw,size=$tmpfs" \
    -e PGDATA=/pgdata/data -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=bank \
    "$img" -c shared_buffers="$sb" -c max_connections=600 >/dev/null
  until docker exec "$srv" pg_isready -q -h 127.0.0.1 -U postgres -d bank 2>/dev/null; do sleep 1; done
  sleep 2
  stat="/sys/fs/cgroup/system.slice/docker-$(docker inspect -f '{{.Id}}' "$srv").scope/cpu.stat"
  docker run --name "$cli" --network "$net" -v "$here/client-bin:/app:ro" -v "$d":/out -v "$stat":/server-cpu.stat:ro \
    "$netimg" dotnet /app/BankBench.dll --hosts "$srv" --database bank --workers "$w" --rows 2000 --read-percent 50 \
    --warmup "$warm" --duration "$meas" --isolation serializable --out /out --server-cpu-stat /server-cpu.stat \
    > "$d/client.txt" 2>&1 || echo "client exit $?" >> "$d/client.txt"
  docker exec "$srv" psql -h 127.0.0.1 -U postgres -d bank -Atq -c "SELECT version()" > "$d/server-version.txt"
  echo "workers=$w warmup_s=$warm measure_s=$meas memory=$mem shared_buffers=$sb image=$img client_image=$netimg" > "$d/facts.txt"
done
