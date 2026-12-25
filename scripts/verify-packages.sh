#!/usr/bin/env bash
# Run after the release build. Use a fresh directory so a cached tool can't hide a missing package.
set -euo pipefail
out=$(realpath -m "${1:?Supply an empty output directory}")
root=$(cd "$(dirname "$0")/.." && pwd)
tool=ZoneTree.BlobStorage.Server.Daemon
version=$(dotnet msbuild "$root/tools/$tool/$tool.csproj" -getProperty:Version)
rid=$(dotnet msbuild "$root/tools/$tool/$tool.csproj" -getProperty:NETCoreSdkPortableRuntimeIdentifier)
[[ $rid == linux-x64 || $rid == linux-arm64 ]]
mkdir -p "$out"
mkdir "$out/feed" "$out/stage" "$out/release"
for id in ZoneTree.BlobStorage ZoneTree.BlobStorage.Client ZoneTree.BlobStorage.Server; do
  dotnet pack "$root/src/$id" -c Release --no-build -warnaserror -o "$out/feed"
  test -s "$out/feed/$id.$version.snupkg"
  unzip -p "$out/feed/$id.$version.nupkg" "lib/net11.0/$id.xml" > /dev/null
done
dotnet pack "$root/tools/$tool" -c Release --no-restore -warnaserror -o "$out/feed"
echo '<configuration><packageSources><clear/><add key="local" value="feed"/></packageSources></configuration>' > "$out/daemon.config"
dotnet tool install --framework net11.0 --tool-path "$out/installed" --configfile "$out/daemon.config" --version "$version" "$tool"
daemon="$out/installed/ztblobd"
file -L "$daemon" | grep 'ELF'
"$daemon" --version | grep -F "ztblobd $version "
"$daemon" upgrade --help
"$daemon" install --dry-run --non-interactive --name preview --data "$out/preview" --listen 127.0.0.1:0
test ! -e "$out/preview"

# The solution restore populated the cache with third-party dependencies and native build tools.
dotnet publish "$root/tests/ZoneTree.BlobStorage.NativeTests" -c Release -r "$rid" -warnaserror \
  -p:TestPackages=true --source "$out/feed" -o "$out/native"
timeout 180 "$out/native/ZoneTree.BlobStorage.NativeTests" "$daemon"

cp -L "$daemon" "$root/LICENSE" "$root/schemas/ztblobd.schema.json" "$root/tools/$tool/deploy/ztblobd.service" "$root/tools/$tool/deploy/ztblobd.socket" "$out/stage/"
tar -czf "$out/release/ztblobd-$version-$rid.tar.gz" -C "$out/stage" .
if [[ $rid == linux-x64 ]]; then
  cp "$out"/feed/*.nupkg "$out"/feed/*.snupkg "$out/release/"
else
  cp "$out/feed/$tool.$rid.$version.nupkg" "$out/release/"
fi
