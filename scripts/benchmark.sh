#!/usr/bin/env bash
# Publish both processes from this checkout. Only the private, per-run data directory is removed.
set -euo pipefail

if [[ ${1:-} == --help || ${1:-} == -h ]]; then
  cat <<'HELP'
Run scripts/benchmark.sh [options] on Linux x64 or Arm64 with the .NET 11 Native AOT toolchain.
  --workload all|transfer|metadata|append|raw Select operations (default all)
  raw measures sequential file writes with a final sync and with a sync every 16 writes.
  --concurrency N                         Concurrent operations on one connection (default 16)
  --operations N                          Operations per row before data caps (default 20000)
  --sizes-kib N,N,...                     Transfer sizes in KiB (default 1,4,64,1024,4096)
  --mib N                                 Data cap per transfer size and direction (default 512)
  --rounds N                              Repeat the suite on new keys (default 1)
  --output FILE                           New CSV file (default under artifacts/benchmarks)
HELP
  exit 0
fi

root=$(cd "$(dirname "$0")/.." && pwd)
out=${ArtifactsPath:-"$root/artifacts"}/benchmarks
mkdir -p "$out"
out=$(realpath "$out")
case $(uname -m) in
  x86_64) rid=linux-x64 ;;
  aarch64) rid=linux-arm64 ;;
  *) echo "Unsupported CPU" >&2; exit 1 ;;
esac
[[ $(uname -s) == Linux ]] || { echo "Linux required" >&2; exit 1; }

publish() {
  dotnet publish "$root/$1" -c Release -r "$rid" -p:PublishAot=true -warnaserror -o "$out/$2" --verbosity quiet
}
publish tools/ZoneTree.BlobStorage.Server.Daemon daemon
publish benchmarks/ZoneTree.BlobStorage.Benchmarks client
daemon="$out/daemon/ztblobd"
client="$out/client/ZoneTree.BlobStorage.Benchmarks"
for exe in "$daemon" "$client"; do
  file -L "$exe" | grep -q ELF || { echo "Expected a native executable at $exe" >&2; exit 1; }
done

work=$(mktemp -d "$out/run.XXXXXXXX")
pid=
cleanup() {
  local status=$?
  if [[ -n $pid ]]; then
    kill -TERM "$pid" 2>/dev/null || true
    wait "$pid" || status=1
  fi
  if (( status != 0 )) && [[ -f $work/daemon.log ]]; then tail -30 "$work/daemon.log" >&2; fi
  rm -rf -- "$work"
  exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# Ignore any production configuration, credentials or socket activation in the environment.
password=$(cat /proc/sys/kernel/random/uuid)
clean=(env -i PATH="$PATH" HOME="$HOME" TMPDIR="$work" LC_ALL=C)
printf '%s\n' "$password" | "${clean[@]}" "$daemon" init --data "$work/data" --port 0
"${clean[@]}" "$daemon" run --data "$work/data" > "$work/daemon.log" 2>&1 &
pid=$!
for ((i=0; i<600; i++)); do
  port=$(sed -n 's/^ztblobd listening on 127\.0\.0\.1:\([0-9][0-9]*\)$/\1/p' "$work/daemon.log")
  if [[ -n $port ]]; then break; fi
  kill -0 "$pid" 2>/dev/null || break
  sleep 0.05
done
[[ -n $port ]] || { echo 'Daemon failed to start' >&2; exit 1; }

revision=$(git -C "$root" rev-parse --short HEAD 2>/dev/null || echo unknown)
if [[ $revision != unknown ]] && ! git -C "$root" diff --quiet HEAD --; then revision+=-dirty; fi
echo "Native AOT Release  $rid  SDK $(dotnet --version)  $revision"
echo "CPU $(sed -n 's/^model name[[:space:]]*: //p' /proc/cpuinfo | head -1)  $(uname -sr)  $(findmnt -no FSTYPE -T "$work")"
"${clean[@]}" BENCH_PASSWORD="$password" "$client" "$port" "$pid" "$revision" "$out" "$@"
