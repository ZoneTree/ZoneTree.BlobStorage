# ZoneTree.BlobStorage

Single-server blob storage for Linux, targeting .NET 11 and Native AOT.

The initial extraction includes the public API, local volume files, extent checksums,
composite keys and download leases. The container store, network server, client
and daemon are still in development.

## Build and verify

Use the latest stable .NET 11 SDK, Clang and the zlib development headers.
On Linux x64, run the following from the repository root.

```sh
dotnet build -c Release -warnaserror
dotnet publish tests/ZoneTree.BlobStorage.NativeTests -c Release -r linux-x64 -o artifacts/native
./artifacts/native/ZoneTree.BlobStorage.NativeTests
```

The native tests write and reopen a volume, check header and payload corruption,
verify deletion waits for active readers and reopen a ZoneTree after syncing its
write-ahead log.

## Dependencies

[Directory.Packages.props](Directory.Packages.props) pins stable NuGet versions,
including transitive dependencies. Check for updates with
`dotnet package list --outdated --include-transitive`. CI checks the resolved
versions and runs the published native executable on Linux.

## License

[MIT](LICENSE)
