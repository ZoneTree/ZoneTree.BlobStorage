#!/usr/bin/env bash
# Run after the release build. Use a fresh directory so a cached tool can't hide a missing package.
set -euo pipefail
out=${1:?Supply an empty output directory}
# In Git Bash on Windows, use the form of a path that its tools share with dotnet.
if command -v cygpath > /dev/null; then out=$(cygpath -m -a "$out"); else out=$(realpath -m "$out"); fi
# Git Bash may have no unzip, and its tar does not know ZIP files. The tar of Windows reads and writes them.
wintar() { "$(cygpath "$SYSTEMROOT")/System32/tar.exe" "$@"; }
unpack() { if command -v cygpath > /dev/null; then wintar -xOf "$1" "$2"; else unzip -p "$1" "$2"; fi; }
root=$(cd "$(dirname "$0")/.." && pwd)
tool=ZoneTree.BlobStorage.Server.Daemon
property() { dotnet msbuild "$root/tools/$tool/$tool.csproj" -getProperty:"$1" | tr -d '\r'; }
version=$(property Version)
rid=$(property NETCoreSdkPortableRuntimeIdentifier)
[[ $rid == linux-x64 || $rid == linux-arm64 || $rid == win-x64 || $rid == win-arm64 ]]
mkdir -p "$out"
mkdir "$out/feed" "$out/stage" "$out/release"
for id in ZoneTree.BlobStorage ZoneTree.BlobStorage.Client ZoneTree.BlobStorage.Server; do
  dotnet pack "$root/src/$id" -c Release --no-build -warnaserror -o "$out/feed"
  test -s "$out/feed/$id.$version.snupkg"
  unpack "$out/feed/$id.$version.nupkg" "lib/net11.0/$id.xml" > /dev/null
done
dotnet pack "$root/tools/$tool" -c Release --no-restore -warnaserror -o "$out/feed"
echo '<configuration><packageSources><clear/><add key="local" value="feed"/></packageSources></configuration>' > "$out/daemon.config"
# Without a framework, the SDK on Windows Arm64 also downloads an x64 launcher, which only nuget.org has.
framework=()
if [[ $rid == win-arm64 ]]; then framework=(--framework "$(property TargetFramework)"); fi
dotnet tool install "${framework[@]}" --tool-path "$out/installed" --configfile "$out/daemon.config" --version "$version" "$tool"
if [[ $rid == win-* ]]; then
  # The command is a batch file that runs the executable of the package.
  "$out/installed/ztblobd.cmd" --version | grep -F "ztblobd $version "
  daemon=$(find "$out/installed/.store" -name ztblobd.exe)
  [[ $(head -c 2 "$daemon") == MZ ]]
  # The parents of a service directory must belong to administrators, so preview the default one.
  preview=(--name preview)
  data="$(cygpath -m "$ALLUSERSPROFILE")/ZoneTree.BlobStorage/preview"
else
  daemon="$out/installed/ztblobd"
  file -L "$daemon" | grep 'ELF'
  # Small servers and containers have no libicu, so the daemon has to start without it.
  if grep -q libicuuc "$daemon"; then echo "The daemon needs libicu." >&2; exit 1; fi
  data="$out/preview"
  preview=(--name preview --data "$data")
fi
"$daemon" --version | grep -F "ztblobd $version "
"$daemon" upgrade --help
"$daemon" install --dry-run --non-interactive "${preview[@]}" --listen 127.0.0.1:0
test ! -e "$data"

# The solution restore populated the cache with third-party dependencies and native build tools.
dotnet publish "$root/tests/ZoneTree.BlobStorage.NativeTests" -c Release -r "$rid" -warnaserror \
  -p:TestPackages=true --source "$out/feed" -o "$out/native"
timeout 180 "$out/native/ZoneTree.BlobStorage.NativeTests" "$daemon"

cp -L "$daemon" "$root/LICENSE" "$root/schemas/ztblobd.schema.json" "$out/stage/"
if [[ $rid == win-* ]]; then
  (cd "$out/stage" && wintar -a -cf "$out/release/ztblobd-$version-$rid.zip" -- *)
  wintar -tf "$out/release/ztblobd-$version-$rid.zip" | grep -F ztblobd.exe
else
  cp "$root/tools/$tool/deploy/ztblobd.service" "$root/tools/$tool/deploy/ztblobd.socket" "$out/stage/"
  tar -czf "$out/release/ztblobd-$version-$rid.tar.gz" -C "$out/stage" .
fi
if [[ $rid == linux-x64 ]]; then
  cp "$out"/feed/*.nupkg "$out"/feed/*.snupkg "$out/release/"
else
  cp "$out/feed/$tool.$rid.$version.nupkg" "$out/release/"
fi
