namespace ZoneTree.BlobStorage.Server.Daemon;

internal static partial class Cli
{
  static void ValidateUserAction(string action, string name, Dictionary<string, List<string>> flags)
  {
    if (action is not ("list" or "create" or "password" or "permissions" or "disable" or "enable" or "disconnect" or "delete"))
      throw new ArgumentException("Unknown user command. See ztblobd user --help.");
    if (action == "list" ? name != null : string.IsNullOrWhiteSpace(name))
      throw new ArgumentException(action == "list" ? "Listing users takes no account name." : "Supply an account name.");
    if (flags.ContainsKey("password-file") && flags.TryGetValue("certificate-only", out var cert) && bool.Parse(cert.Single()))
      throw new ArgumentException("A certificate-only account has no password.");
    if (action == "permissions" && !(flags.ContainsKey("administrator") && flags.ContainsKey("create-containers") && flags.ContainsKey("back-up")))
      throw new ArgumentException("Set --administrator=true|false, --create-containers=true|false and --back-up=true|false.");
  }

  static async Task ManageUserAsync(IBlobUserManagement client, string action, string name,
      Dictionary<string, List<string>> flags, Func<string> newPassword, CancellationToken token)
  {
    bool Granted(string flag) => flags.TryGetValue(flag, out var value) && bool.Parse(value.Single());
    BlobUserPermissions Grants() => new()
    {
      IsAdmin = Granted("administrator"),
      CanCreate = Granted("create-containers"),
      CanBackUp = Granted("back-up")
    };

    switch (action)
    {
      case "list":
        var users = await client.GetUsersAsync(token);
        Console.WriteLine("NAME\tADMIN\tCREATE\tBACK_UP\tDISABLED\tCERTIFICATE_ONLY");
        foreach (var user in users)
          Console.WriteLine($"{user.Name}\t{user.IsAdmin}\t{user.CanCreate}\t{user.CanBackUp}\t{user.IsDisabled}\t{user.IsCertificateOnly}");
        break;
      case "create" when flags.TryGetValue("certificate-only", out var cert) && bool.Parse(cert.Single()):
        await client.CreateCertificateUserAsync(name, Grants(), token);
        break;
      case "create": await client.CreateUserAsync(name, newPassword(), Grants(), token); break;
      case "password": await client.ChangePasswordAsync(name, newPassword(), token); break;
      case "permissions": await client.SetPermissionsAsync(name, Grants(), token); break;
      case "disable": await client.DisableUserAsync(name, token); break;
      case "enable": await client.EnableUserAsync(name, token); break;
      case "disconnect": await client.DisconnectUserAsync(name, token); break;
      case "delete": await client.DeleteUserAsync(name, token); break;
      default: throw new ArgumentException("Unknown user command.");
    }
  }
}
