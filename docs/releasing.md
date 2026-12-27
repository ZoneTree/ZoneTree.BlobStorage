# Build, test and publish

[Overview](../README.md) · [Feature matrix](feature-matrix.md) · [Daemon guide](ztblobd.md) · [Storage](storage.md) · [Backup and restore](backup.md)

## Verify a release locally

Use Linux or Windows on x64 or Arm64, the latest stable .NET 11 SDK satisfying
[global.json](../global.json), Clang, Bash,
`file`, `unzip` and GNU core utilities. On Windows, use the C++ build tools of
Visual Studio instead of Clang, and Git Bash. `file` and `unzip` are not needed there.
Run these commands from the repository root.
Use a fresh output directory and package cache when retesting the same version.

```sh
out="$PWD/artifacts/check-$(date +%s)"
export NUGET_PACKAGES="$out/cache"
dotnet build -c Release -warnaserror
dotnet test tests/ZoneTree.BlobStorage.Tests -c Release --no-build --filter 'TestCategory!=Service'
bash scripts/verify-packages.sh "$out"
"$out/installed/ztblobd" --version
"$out/installed/ztblobd" help upgrade
```

The [verification script](../scripts/verify-packages.sh) packs the libraries
and the native tool into `feed/`, installs the command in `installed/` using
only that feed, and previews an installation. It compiles a Native AOT test
application against the packaged public APIs and runs it against the installed
daemon. The build supplies the third-party dependencies in the cache.

The `release/` directory contains the files contributed by the current
system. Linux x64 supplies the three library packages and symbols,
the tool selector, its native package and a standalone archive. Linux Arm64,
Windows x64 and Windows Arm64 supply their native package and archive. Use the
complete set from the four runners for a public release. The selector references
all four runtimes.

The normal test suite exercises installation, rollback and removal against a
simulated service manager. [CI](../.github/workflows/dotnet.yml) also installs
real named services on disposable Linux and Windows runners. On Linux that needs
passwordless sudo and systemd, on Windows an administrator. The tests create
accounts and persistent data. Keep `ZTBLOBD_TEST_LINUX_SERVICE` and
`ZTBLOBD_TEST_WINDOWS_SERVICE` unset on development and production hosts.

## Publish from GitHub Actions

The [Publish NuGet Packages workflow](../.github/workflows/publish-nuget.yml)
runs manually. CI skips pushes to `main` and pull requests that change only
files under `docs/` or Markdown files (`.md`). The release workflow always
runs verification on all four runners.

1. Set a new stable `major.minor.patch` version in
   [Directory.Build.props](../Directory.Build.props). All packages use that
   version. Commit the change and push the release commit.
2. In **Actions → Publish NuGet Packages → Run workflow**, select the release
   ref and leave **publish** off. Check all four runners and download their
   `packages-*` artifacts to inspect the results. This run skips NuGet authentication, package pushes and tagging.
3. Verify that the publishing account has a NuGet.org trusted publishing
   policy for GitHub owner `ZoneTree`, repository `ZoneTree.BlobStorage`
   and workflow file `publish-nuget.yml`. Create it if needed. The login
   step uses `koculu`. Adjust the workflow and package metadata for a different
   owner. The account must be able to publish all eight package IDs. The job
   requests an OIDC token and write access to repository contents.
4. Run the workflow again on the intended commit with **publish** enabled.
   It checks the tag and all package versions for conflicts, rebuilds and
   tests on all four runners, then verifies the assembled package set.
   The NuGet login obtains a short-lived API key for this run.

The push order is `ZoneTree.BlobStorage`, then `.Client` and `.Server`,
then the daemon's `.linux-x64`, `.linux-arm64`, `.win-x64` and `.win-arm64`
packages and finally
`ZoneTree.BlobStorage.Server.Daemon`. Library symbol packages accompany
their assemblies. After the pushes succeed, GitHub creates `v<version>` on
the tested commit and attaches packages, symbols, standalone archives and
a SHA-256 checksum file for the archives.

NuGet pushes are separate operations. If a push fails, review the run summary
and NuGet.org before retrying. Already published package versions cannot be
replaced. For a partial release, use the tested artifacts to finish the
missing uploads or publish a complete new version.

Updating the tool leaves existing system services on their installed
executables. Follow the [per-instance upgrade procedure](ztblobd.md#upgrade)
after installing a new tool version.
