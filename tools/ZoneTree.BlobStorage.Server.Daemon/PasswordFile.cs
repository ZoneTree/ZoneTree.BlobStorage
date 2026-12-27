using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>What a machine offers to encrypt passwords with.</summary>
/// <param name="IdFile">The file with the ID of the machine.</param>
/// <param name="Credentials">The program that encrypts for an account, with the TPM where there is one.</param>
internal sealed record PasswordKeys(string IdFile = "/etc/machine-id", string Credentials = "/usr/bin/systemd-creds")
{
  internal static readonly PasswordKeys Machine = new();
}

/// <summary>A file with one password, as plain text or encrypted so that a copy of the file is of no use elsewhere.</summary>
/// <remarks>
/// systemd encrypts it for the account that owns the file, from version 256. Without that, the key comes from the ID of
/// the machine, which every local program can read. Windows encrypts it for the account that stores it. For a service it
/// encrypts for the machine, and the permissions of the file keep others out. The file says which of these it is, and no
/// other way is tried.
/// </remarks>
internal static class PasswordFile
{
  const string SystemdMarker = "ztblobd-password-systemd:";
  const string MachineMarker = "ztblobd-password-machine:";
  const string WindowsMarker = "ztblobd-password-windows:";
  const int SaltLength = 16;
  static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
  static readonly int NonceLength = AesGcm.NonceByteSizes.MaxSize;
  static readonly int TagLength = AesGcm.TagByteSizes.MaxSize;

  /// <summary>Reads the password of a file of any kind.</summary>
  /// <exception cref="ArgumentException">The file is open to other users, has no password, or is of another machine or account.</exception>
  internal static string Read(string path, PasswordKeys keys = null)
  {
    keys ??= PasswordKeys.Machine;
    path = Path.GetFullPath(path);
    string password;
    using (var file = File.OpenRead(path))
    {
      if (OperatingSystem.IsWindows())
      {
        if (LocalFiles.IsOpenToUsers(new FileInfo(path).GetAccessControl()))
          throw new ArgumentException($"Every user of this machine can read the password file {path}. Run icacls {Cli.Quote(path)} /inheritance:r /grant:r \"${{env:USERNAME}}:F\" in PowerShell, and change the password if others use the machine.");
      }
      // Whatever puts secrets below /run guards them itself, and containers get theirs there with any mode.
      else if ((File.GetUnixFileMode(file.SafeFileHandle) & UnixFileMode.OtherRead) != 0 && !path.StartsWith("/run/", StringComparison.Ordinal))
        throw new ArgumentException($"Every user of this machine can read the password file {path}. Run chmod 600 {Cli.Quote(path)}, and change the password if others use the machine.");
      using var reader = new StreamReader(file);
      password = reader.ReadToEnd().TrimEnd('\r', '\n');
      if (password.StartsWith(SystemdMarker, StringComparison.Ordinal))
        password = AskSystemd(password[SystemdMarker.Length..], path, OperatingSystem.IsLinux() ? DataDirectory.Status(file.SafeFileHandle).Owner : 0, keys);
      else if (password.StartsWith(MachineMarker, StringComparison.Ordinal))
        password = Decrypt(password[MachineMarker.Length..], path, keys);
      else if (password.StartsWith(WindowsMarker, StringComparison.Ordinal))
        password = AskWindows(password[WindowsMarker.Length..], path);
    }
    return IsValid(password) ? password : throw new ArgumentException($"The password file {path} needs a single line that is not empty.");
  }

  internal static bool IsValid(string password) => !string.IsNullOrEmpty(password) && !password.Contains('\r') && !password.Contains('\n');

  /// <summary>Writes a file with an encrypted password that only its owner can read.</summary>
  /// <param name="path">The file.</param>
  /// <param name="password">The password.</param>
  /// <param name="replace">Whether to replace a file that is there.</param>
  /// <param name="account">The account that gets the file. Without one, root gives it to the owner of its directory.</param>
  /// <param name="keys">What to encrypt with.</param>
  /// <returns>Why systemd could not encrypt it, so that the ID of the machine did; null if systemd did.</returns>
  [SupportedOSPlatform("linux")]
  internal static string Write(string path, string password, bool replace, ServiceAccount account = null, PasswordKeys keys = null)
  {
    keys ??= PasswordKeys.Machine;
    path = Path.GetFullPath(path);
    var pending = path + "." + Guid.NewGuid().ToString("N");
    try
    {
      string problem;
      using (var file = new FileStream(pending, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = DataRoot.PrivateMode }))
      {
        // Root writes it for the account that uses it, such as that of a service in its data root.
        if (account != null)
          DataDirectory.GiveTo(account.UserId, account.GroupId, file.SafeFileHandle);
        else if (Environment.IsPrivilegedProcess)
          DataDirectory.GiveToOwnerOf(Path.GetDirectoryName(path), file.SafeFileHandle);
        (var text, problem) = EncryptWithSystemd(password, DataDirectory.Status(file.SafeFileHandle).Owner, keys);
        file.Write(Encoding.ASCII.GetBytes((text ?? Encrypt(password, keys)) + "\n"));
        file.Flush(true);
      }
      File.Move(pending, path, replace);
      return problem;
    }
    finally { File.Delete(pending); }
  }

  /// <summary>Writes a file with a password that Windows encrypts for this account, or for the machine if a service is to read it.</summary>
  /// <param name="path">The file.</param>
  /// <param name="password">The password.</param>
  /// <param name="replace">Whether to replace a file that is there.</param>
  /// <param name="service">The account of the service that gets the file, along with administrators.</param>
  [SupportedOSPlatform("windows")]
  internal static void WriteForWindows(string path, string password, bool replace, SecurityIdentifier service = null)
  {
    path = Path.GetFullPath(path);
    var pending = path + "." + Guid.NewGuid().ToString("N");
    try
    {
      // An account can only encrypt for itself, not for that of a service.
      var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Encoding.ASCII.GetBytes(WindowsMarker),
          service == null ? DataProtectionScope.CurrentUser : DataProtectionScope.LocalMachine);
      using (var file = LocalFiles.OpenPrivateFile(pending, FileMode.CreateNew, FileAccess.Write))
      {
        file.Write(Encoding.ASCII.GetBytes(WindowsMarker + Convert.ToBase64String(encrypted) + "\n"));
        file.Flush(true);
      }
      if (service != null)
        WindowsPaths.GrantFile(pending, service);
      File.Move(pending, path, replace);
    }
    finally { File.Delete(pending); }
  }

  static string AskWindows(string encrypted, string path)
  {
    if (!OperatingSystem.IsWindows())
      throw new ArgumentException($"The password file {path} was encrypted on Windows. {EnterAgain(path)}");
    try
    {
      return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(encrypted), Encoding.ASCII.GetBytes(WindowsMarker), DataProtectionScope.CurrentUser));
    }
    catch (Exception error) when (error is FormatException or CryptographicException)
    {
      throw new ArgumentException($"Windows could not decrypt the password file {path}. It is damaged, or of another machine or account. {EnterAgain(path)}");
    }
  }

  static string EnterAgain(string path) => $"Enter the password again with ztblobd protect-password --replace {Cli.Quote(path)}.";

  static (string Text, string Problem) EncryptWithSystemd(string password, uint owner, PasswordKeys keys)
  {
    // A firmware update must not lock the password up, so it depends on the TPM but not on what the machine booted.
    var (encrypted, problem) = RunSystemd(keys, owner, password, "--tpm2-pcrs=", "--tpm2-public-key-pcrs=", "encrypt");
    if (problem != null)
      return (null, problem);
    encrypted = string.Concat(encrypted.Where(static c => !char.IsWhiteSpace(c)));
    var (decrypted, failure) = RunSystemd(keys, owner, encrypted, "--newline=no", "decrypt");
    return decrypted == password ? (SystemdMarker + encrypted, null) : (null, failure ?? "systemd-creds returned another password.");
  }

  static string AskSystemd(string encrypted, string path, uint owner, PasswordKeys keys)
  {
    var (password, problem) = RunSystemd(keys, owner, encrypted, "--newline=no", "decrypt");
    return problem == null ? password : throw new ArgumentException($"systemd could not decrypt the password file {path}. {problem} " +
        $"If the file is damaged, or of another machine or account, enter the password again with ztblobd protect-password --replace {Cli.Quote(path)}.");
  }

  /// <summary>Encrypts or decrypts for an account. The password goes through pipes only, as others can see the arguments of a program.</summary>
  static (string Output, string Problem) RunSystemd(PasswordKeys keys, uint owner, string input, params string[] arguments)
  {
    if (!File.Exists(keys.Credentials))
      return (null, "This machine has no systemd-creds.");
    var start = new ProcessStartInfo(keys.Credentials)
    {
      RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
      StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
    };
    // An account may only name itself. Root names the owner of the file.
    start.ArgumentList.Add(Environment.IsPrivilegedProcess ? $"--uid={owner}" : "--user");
    foreach (var argument in new[] { "--name=ztblobd-password", "--no-ask-password", "--quiet" }.Concat(arguments).Append("-").Append("-"))
      start.ArgumentList.Add(argument);
    try
    {
      using var process = Process.Start(start);
      var output = process.StandardOutput.ReadToEndAsync();
      var errors = process.StandardError.ReadToEndAsync();
      try { process.StandardInput.Write(input); process.StandardInput.Close(); }
      catch (IOException) { } // It ended early, and says why.
      if (!process.WaitForExit(Patience))
      {
        process.Kill();
        return (null, "systemd-creds did not answer.");
      }
      return process.ExitCode == 0 ? (output.GetAwaiter().GetResult(), null)
          : (null, $"systemd-creds says: {errors.GetAwaiter().GetResult().ReplaceLineEndings(" ").Trim()}");
    }
    catch (Win32Exception error) { return (null, $"systemd-creds did not start. {error.Message}"); }
  }

  static string Encrypt(string password, PasswordKeys keys)
  {
    var plain = Encoding.UTF8.GetBytes(password);
    var output = new byte[SaltLength + NonceLength + plain.Length + TagLength];
    RandomNumberGenerator.Fill(output.AsSpan(0, SaltLength + NonceLength));
    using var cipher = new AesGcm(Key(output.AsSpan(0, SaltLength), keys.IdFile), TagLength);
    cipher.Encrypt(output.AsSpan(SaltLength, NonceLength), plain, output.AsSpan(SaltLength + NonceLength, plain.Length), output.AsSpan(^TagLength..),
        Encoding.ASCII.GetBytes(MachineMarker));
    return MachineMarker + Convert.ToBase64String(output);
  }

  static string Decrypt(string text, string path, PasswordKeys keys)
  {
    try
    {
      var input = Convert.FromBase64String(text);
      if (input.Length > SaltLength + NonceLength + TagLength)
      {
        using var cipher = new AesGcm(Key(input.AsSpan(0, SaltLength), keys.IdFile), TagLength);
        var plain = new byte[input.Length - SaltLength - NonceLength - TagLength];
        cipher.Decrypt(input.AsSpan(SaltLength, NonceLength), input.AsSpan(SaltLength + NonceLength, plain.Length), input.AsSpan(^TagLength..), plain,
            Encoding.ASCII.GetBytes(MachineMarker));
        return Encoding.UTF8.GetString(plain);
      }
    }
    catch (Exception error) when (error is FormatException or AuthenticationTagMismatchException) { }
    throw new ArgumentException($"The password file {path} was encrypted on another machine, or is damaged. {EnterAgain(path)}");
  }

  static byte[] Key(ReadOnlySpan<byte> salt, string machineIdFile)
  {
    var id = File.Exists(machineIdFile) ? File.ReadAllText(machineIdFile).Trim() : "";
    // A new image has no ID until its first boot, or says "uninitialized".
    if (id.Length != 32 || !id.All(char.IsAsciiHexDigit) || id.All(static digit => digit == '0'))
      throw new InvalidOperationException($"This machine has no ID in {machineIdFile} to encrypt passwords with. Use a plain password file with mode 0600.");
    var key = new byte[32];
    HKDF.DeriveKey(HashAlgorithmName.SHA256, Convert.FromHexString(id), key, salt, "ztblobd password file"u8);
    return key;
  }
}
