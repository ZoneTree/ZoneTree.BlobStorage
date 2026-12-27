using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ZoneTree.BlobStorage.Client;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  /// <summary>A command on blobs or containers.</summary>
  /// <param name="Usage">Its arguments, for the error if they do not fit.</param>
  /// <param name="Least">The fewest arguments besides its options.</param>
  /// <param name="Most">The most of them.</param>
  /// <param name="Run">What it does. Returns the exit code.</param>
  /// <param name="Flags">Its own options.</param>
  sealed record BlobCommand(string Usage, int Least, int Most, Func<BlobSession, CancellationToken, Task<int>> Run,
      params (string Flag, bool IsSwitch, bool IsList)[] Flags);

  static readonly Dictionary<string, BlobCommand> BlobCommands = new()
  {
    ["blob list"] = new("<container>[/<prefix>]", 1, 1, static (session, token) => session.ListAsync(token), ("recursive", true, false), ("versions", true, false)),
    ["blob upload"] = new("<file or directory>... <container>[/<name or folder/>]", 2, int.MaxValue, static (session, token) => session.UploadAsync(token),
        ("content-type", false, false), ("metadata", false, true), ("skip-existing", true, false)),
    ["blob download"] = new("<container>/<name or folder/> [<file or directory>]", 1, 2, static (session, token) => session.DownloadAsync(token),
        ("version", false, false), ("skip-existing", true, false)),
    ["blob show"] = new("<container>/<name>", 1, 1, static (session, token) => session.ShowAsync(token), ("version", false, false)),
    ["blob copy"] = new("<container>/<name> <container>/<name or folder/>", 2, 2, static (session, token) => session.CopyAsync(token), ("version", false, false)),
    ["blob rename"] = new("<container>/<name> <container>/<new name or folder/>", 2, 2, static (session, token) => session.RenameAsync(token)),
    ["blob delete"] = new("<container>/<name or folder/>...", 1, int.MaxValue, static (session, token) => session.DeleteAsync(token),
        ("recursive", true, false), ("version", false, false)),
    ["blob restore"] = new("<container>/<name> --version <version>", 1, 1, static (session, token) => session.RestoreAsync(token), ("version", false, false)),
    ["container list"] = new("no arguments", 0, 0, static (session, token) => session.ListContainersAsync(token)),
    ["container create"] = new("<name>", 1, 1, static (session, token) => session.CreateContainerAsync(token), ("versioning", true, false)),
    ["container show"] = new("<name>", 1, 1, static (session, token) => session.ShowContainerAsync(token)),
    ["container grant"] = new("<name> <user> <permissions>, or <name> <permissions> --everyone", 2, 3, static (session, token) => session.GrantAsync(token),
        ("everyone", true, false)),
    ["container delete"] = new("<name>", 1, 1, static (session, token) => session.DeleteContainerAsync(token), ("recursive", true, false))
  };

  /// <summary>The options that say which server to use, and how to log in there.</summary>
  static IEnumerable<(string Flag, bool IsSwitch, bool IsList)> ConnectionFlags =>
      [.. BackupSettings.LoginFlags.Select(static flag => (flag.Flag, flag.IsSwitch, false)), ("data", false, false), ("config", false, false),
      ("anonymous", true, false), ("no-color", true, false)];

  static async Task<int> BlobAsync(string group, string[] args, Func<string, string> env, CliTerminal ui, CancellationToken token)
  {
    if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
      return ui.Help(group);
    var command = $"{group} {args[0]}";
    if (!BlobCommands.TryGetValue(command, out var known))
      return ui.Failure(group, $"Unknown {group} command '{args[0]}'.", 2);
    var flagsKnown = known.Flags.Concat(ConnectionFlags);
    if (group == "blob")
      flagsKnown = flagsKnown.Concat([("key-file", false, true), ("name-key-file", false, false)]);
    var words = new List<string>();
    if (!TryParseFlags(args[1..], flagsKnown, out var flags, out var error, allowFlagValues: false, words))
      return ui.Failure(group, error, 2);
    if (words.Count < known.Least || words.Count > known.Most)
      return ui.Failure(group, $"{command} takes {known.Usage}.", 2);
    try
    {
      string Get(string flag) => flags.GetValueOrDefault(flag)?.Single();
      foreach (var (flag, _, _) in flagsKnown.Where(flag => flag.IsSwitch && Get(flag.Flag) is { } value && !bool.TryParse(value, out _)))
        throw new ArgumentException($"--{flag} is true or false.");
      var encryption = group == "blob" ? Encryption(flags, env) : null;
      // An upload from standard input leaves no line there for the password.
      await using var client = await ConnectAsync(flags, env, inputIsContent: words.Contains("-") && command == "blob upload", token);
      return await known.Run(new BlobSession(client, encryption, words, Get, flags.GetValueOrDefault("metadata") ?? [], command, ui), token);
    }
    catch (OperationCanceledException)
    {
      Console.Error.WriteLine("Interrupted.");
      return 130;
    }
    catch (Exception failure)
    {
      return ui.Failure(group, MessageOf(failure), failure is ArgumentException or FormatException or JsonException ? 2 : 1);
    }
  }

  /// <summary>The message of an error without the name of a parameter, which says nothing on a command line.</summary>
  internal static string MessageOf(Exception error)
      => error is ArgumentException && error.Message.LastIndexOf(" (Parameter '", StringComparison.Ordinal) is > 0 and var end ? error.Message[..end] : error.Message;

  static BlobEncryptionOptions Encryption(Dictionary<string, List<string>> flags, Func<string, string> env)
  {
    static List<string> One(string value) => value == null ? null : [value];
    static BlobEncryptionKey ReadKey(string file) => BlobEncryptionKey.Parse(PasswordFile.Read(file));
    var files = flags.GetValueOrDefault("key-file") ?? One(env("ZTBLOBD_KEY_FILE"));
    var nameFile = flags.GetValueOrDefault("name-key-file")?.Single() ?? env("ZTBLOBD_NAME_KEY_FILE");
    if (files == null)
      return nameFile == null ? null : throw new ArgumentException("--name-key-file needs --key-file, with the key of the contents.");
    return new()
    {
      Key = ReadKey(files[0]),
      OlderKeys = [.. files.Skip(1).Select(ReadKey)],
      NameKey = nameFile == null ? null : ReadKey(nameFile)
    };
  }

  /// <summary>Connects to the server that the options or the environment name, or to the one on this machine.</summary>
  static async Task<ZoneTreeBlobClient> ConnectAsync(Dictionary<string, List<string>> flags, Func<string, string> env, bool inputIsContent, CancellationToken token)
  {
    string Get(string flag) => flags.GetValueOrDefault(flag)?.Single();
    string Setting(string flag) => Get(flag) ?? env("ZTBLOBD_" + flag.Replace('-', '_').ToUpperInvariant());
    var (server, data, file) = (Get("server"), Get("data"), Get("config"));
    if (server != null && (data ?? file) != null)
      throw new ArgumentException("Use --server, or --data and --config for a server on this machine.");
    if (server == null && data == null && file == null)
    {
      server = env("ZTBLOBD_SERVER");
      if (server == null)
        (data, file) = (env("ZTBLOBD_DATA_ROOT"), env("ZTBLOBD_CONFIG"));
    }
    var certificate = Setting("tls-client-certificate");
    var key = Setting("tls-client-key");
    var authority = Setting("tls-root-certificate");
    if (key != null && certificate == null)
      throw new ArgumentException("--tls-client-key needs --tls-client-certificate.");
    var user = Setting("user");
    ServerAddress address;
    if ((data ?? file) != null)
    {
      var root = new DataRoot(data ?? Path.GetDirectoryName(Path.GetFullPath(file)));
      address = ServerAddress.Of(Configure(root, root.ReadConfig(file), flags, env), root.Root, tcpOnly: certificate != null || authority != null);
    }
    else
    {
      var (host, port, socket) = BackupSettings.ParseServer(server ?? "127.0.0.1");
      address = new(host, port, socket, socket == null && bool.Parse(Setting("allow-unencrypted-tcp") ?? "false"),
          // Without a name on a socket, it is the Linux account that logs in.
          PeerLogin: socket != null && user == null);
    }
    var anonymous = bool.Parse(Setting("anonymous") ?? "false");
    string password = null;
    if (!anonymous)
    {
      user ??= address.PeerLogin ? Environment.UserName : "admin";
      password = Setting("password-file") is { } path ? PasswordFile.Read(path) : env("ZTBLOBD_PASSWORD");
      if (password == null && certificate == null && !address.PeerLogin)
      {
        if (inputIsContent)
          throw new ArgumentException("Supply --password-file or ZTBLOBD_PASSWORD, as standard input has the content.");
        // Standard output may be the content of a blob.
        password = Console.IsInputRedirected ? Console.ReadLine() : Prompt($"Password of {user} on {address}: ", Console.Error);
        if (!PasswordFile.IsValid(password))
          throw new ArgumentException("Supply a password with --password-file, ZTBLOBD_PASSWORD, or a line of standard input.");
      }
    }
    using var clientCertificate = certificate == null ? null : X509Certificate2.CreateFromPemFile(certificate, key ?? certificate);
    using var rootCertificate = authority == null ? null : X509Certificate2.CreateFromPem(File.ReadAllText(authority));
    return await ZoneTreeBlobClient.ConnectAsync(new()
    {
      Host = address.Host,
      Port = address.Port,
      UnixSocket = address.Socket,
      AllowUnencryptedTcp = address.AllowUnencryptedTcp,
      UseTls = address.UseTls,
      TlsClientCertificate = clientCertificate,
      TlsRootCertificate = rootCertificate,
      Anonymous = anonymous,
      UserName = user,
      Password = password
    }, token);
  }
}
