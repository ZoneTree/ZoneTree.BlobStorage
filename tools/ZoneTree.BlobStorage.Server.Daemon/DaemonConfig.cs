using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZoneTree.BlobStorage.Server.Daemon;

[JsonSourceGenerationOptions(WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DaemonConfig))]
[JsonSerializable(typeof(Login[]))]
internal partial class ConfigJson : JsonSerializerContext;

internal sealed record Login(string Name, byte[] Salt, int Iterations, byte[] StoredKey, byte[] ServerKey, bool Admin, bool CanCreate)
{
  internal static Login From(ZoneTreeBlobUser user) => new(user.Name, user.Salt.ToArray(), user.Iterations,
      user.StoredKey.ToArray(), user.ServerKey.ToArray(), user.IsAdmin, user.CanCreate);

  internal ZoneTreeBlobUser User() => ZoneTreeBlobUser.FromCredential(Name, Salt, Iterations, StoredKey, ServerKey, Admin, CanCreate);
}

internal sealed record DaemonConfig
{
  public string Address { get; init; } = "127.0.0.1";
  public int Port { get; init; } = 7800;
  public string UnixSocket { get; init; }
  public string Certificate { get; init; }
  public string PrivateKey { get; init; }
  public int MaxConnections { get; init; } = 1024;
  public int MaxUploadsPerConnection { get; init; } = 128;
  public BlobStorageOptions Storage { get; init; } = new();

  internal EndPoint[] EndPoints(string root)
  {
    var endpoints = new List<EndPoint>();
    if (Address != null)
      endpoints.Add(new IPEndPoint(IPAddress.Parse(Address), Port));
    if (UnixSocket != null)
      endpoints.Add(new UnixDomainSocketEndPoint(Path.GetFullPath(UnixSocket, root)));
    if (endpoints.Count == 0)
      throw new InvalidDataException("Configure a TCP address or a Unix socket.");
    return [.. endpoints];
  }
}

internal sealed class DataRoot(string directory)
{
  internal string Root { get; } = Path.GetFullPath(directory);
  internal string Data => Path.Combine(Root, "storage");
  string Config => Path.Combine(Root, "ztblobd.json");
  string Accounts => Path.Combine(Root, "users.json");

  internal DaemonConfig ReadConfig() => JsonSerializer.Deserialize(File.ReadAllBytes(Config), ConfigJson.Default.DaemonConfig)
      ?? throw new InvalidDataException("Empty daemon configuration.");

  internal Login[] ReadUsers() => JsonSerializer.Deserialize(File.ReadAllBytes(Accounts), ConfigJson.Default.LoginArray)
      ?? throw new InvalidDataException("Empty login file.");

  internal FileStream Lock()
  {
    Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return new FileStream(Path.Combine(Root, ".ztblobd.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }

  internal void RequireNew()
  {
    if (File.Exists(Config) || File.Exists(Accounts) || Path.Exists(Data))
      throw new InvalidOperationException("The selected directory already contains a server.");
  }

  internal void Initialize(DaemonConfig options, Login administrator)
  {
    Write(Config, JsonSerializer.SerializeToUtf8Bytes(options, ConfigJson.Default.DaemonConfig), false);
    SaveUsers([administrator], false);
  }

  internal void SaveUsers(Login[] users, bool replace = true)
      => Write(Accounts, JsonSerializer.SerializeToUtf8Bytes(users, ConfigJson.Default.LoginArray), replace);

  void Write(string path, byte[] bytes, bool replace)
  {
    var pending = path + "." + Guid.NewGuid().ToString("N");
    try
    {
      using (var file = new FileStream(pending, new FileStreamOptions
      {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
      }))
      {
        file.Write(bytes);
        file.Flush(true);
      }
      File.Move(pending, path, overwrite: replace);
      new AbstractFileStream.LocalFileStreamProvider().SyncDirectory(Root);
    }
    finally { File.Delete(pending); }
  }
}
