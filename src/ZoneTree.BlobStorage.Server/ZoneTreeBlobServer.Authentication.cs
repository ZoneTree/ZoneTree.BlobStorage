using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PureGate.Socket.Linux;
using PureGate.Socket.Transport;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Client certificate requirements for TCP listeners.</summary>
public enum ZoneTreeBlobClientCertificateMode
{
  /// <summary>Do not require a client certificate.</summary>
  None,
  /// <summary>Require a trusted client certificate and a password.</summary>
  VerifyCA,
  /// <summary>Also bind the certificate to the account name. Allows certificate-only accounts.</summary>
  VerifyFull
}

public sealed partial class ZoneTreeBlobServer
{
  static readonly UnixPeerAuthentication PeerLogins = new()
  {
    AuthorizePeerAsync = static (credentials, identity, _) =>
        ValueTask.FromResult(UnixUsers.NameOf(credentials.UserId) is { } name &&
            string.Equals(name, ZoneTreeBlobUser.NameOf(identity), StringComparison.Ordinal))
  };

  /// <summary>What does not go together in the settings of who may connect.</summary>
  internal static IEnumerable<string> AccessProblems(bool allowUnencryptedTcp, bool allowAnonymousAccess, bool allowAnonymousContainerCreation,
      bool tls, ZoneTreeBlobClientCertificateMode mode)
  {
    if (allowUnencryptedTcp && tls)
      yield return "AllowUnencryptedTcp cannot be combined with a TLS certificate.";
    if (allowAnonymousAccess && mode != ZoneTreeBlobClientCertificateMode.None)
      yield return "AllowAnonymousAccess cannot be combined with mandatory client certificates.";
    if (allowAnonymousContainerCreation && !allowAnonymousAccess)
      yield return "AllowAnonymousContainerCreation requires AllowAnonymousAccess.";
  }

  static void CheckAuthentication(ZoneTreeBlobServerOptions options)
  {
    if (AccessProblems(options.AllowUnencryptedTcp, options.AllowAnonymousAccess, options.AllowAnonymousContainerCreation,
        options.TlsCertificate != null, options.TlsClientCertificateMode).FirstOrDefault() is { } problem)
      throw new ArgumentException(problem);
    if (options.UnixPeerLogins && !OperatingSystem.IsLinux())
      throw new PlatformNotSupportedException("Unix peer logins require Linux.");
    var mode = options.TlsClientCertificateMode;
    if (!Enum.IsDefined(mode))
      throw new ArgumentOutOfRangeException(nameof(options.TlsClientCertificateMode));
    if (mode != ZoneTreeBlobClientCertificateMode.None && options.TlsCertificate == null)
      throw new ArgumentException("Client certificate authentication requires a TLS server certificate.");
    if ((mode == ZoneTreeBlobClientCertificateMode.None) != (options.TlsClientCertificateRoots.Count == 0))
      throw new ArgumentException("The client CA list must be empty for None and nonempty for VerifyCA or VerifyFull.");
  }

  /// <summary>
  /// The TLS of TCP endpoints: the server's certificate, and the client's when the options require one: trusted
  /// by the roots alone, for client authentication, unexpired. With VerifyFull, PureGate.Socket checks after the
  /// handshake's proof, before ready, that it names the user.
  /// </summary>
  static TlsSocketStreamFilter TlsFilter(ZoneTreeBlobServerOptions options)
  {
    var certificate = options.TlsCertificate;
    var mode = options.TlsClientCertificateMode;
    X509ChainPolicy roots = null;
    if (mode != ZoneTreeBlobClientCertificateMode.None)
    {
      roots = new X509ChainPolicy
      {
        DisableCertificateDownloads = true,
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        RevocationMode = X509RevocationMode.NoCheck,
      };
      roots.CustomTrustStore.AddRange(options.TlsClientCertificateRoots);
      roots.ApplicationPolicy.Add(new Oid(ClientAuthentication));
    }
    return new TlsSocketStreamFilter(
        _ => throw new NotSupportedException("A server's TLS answers connections; it does not make them."),
        _ => new SslServerAuthenticationOptions
        {
          ServerCertificate = certificate,
          EnabledSslProtocols = SslProtocols.None,
          CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
          ClientCertificateRequired = mode != ZoneTreeBlobClientCertificateMode.None,
          // A connection's chain may add to the policy's stores: each gets a copy.
          CertificateChainPolicy = roots?.Clone(),
        })
    {
      RemoteNodeValidation = mode == ZoneTreeBlobClientCertificateMode.VerifyFull
          ? static (cert, identity) => CertificateNamesUser(cert, ZoneTreeBlobUser.NameOf(identity)) : null,
    };
  }

  /// <summary>The extended key usage of a certificate for TLS client authentication.</summary>
  const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

  /// <summary>
  /// True when a client's certificate names a user: one of its DNS subject alternative names is the user's name,
  /// or, when it has none, its subject's common name is. Compared exactly, as user names are: not as host names,
  /// which match without regard to case.
  /// </summary>
  internal static bool CertificateNamesUser(X509Certificate2 certificate, string user)
  {
    if (certificate == null || string.IsNullOrEmpty(user))
      return false;
    try
    {
      var hasDnsNames = false;
      foreach (var extension in certificate.Extensions)
      {
        if (extension.Oid?.Value != SubjectAlternativeName)
          continue;
        var names = extension as X509SubjectAlternativeNameExtension ?? new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical);
        foreach (var name in names.EnumerateDnsNames())
        {
          if (string.Equals(name, user, StringComparison.Ordinal))
            return true;
          hasDnsNames = true;
        }
      }
      if (hasDnsNames)
        return false;
      foreach (var name in certificate.SubjectName.EnumerateRelativeDistinguishedNames())
      {
        if (!name.HasMultipleElements && name.GetSingleElementType().Value == CommonName
            && string.Equals(name.GetSingleElementValue(), user, StringComparison.Ordinal))
        {
          return true;
        }
      }
      return false;
    }
    catch (CryptographicException)
    {
      return false;
    }
  }

  const string SubjectAlternativeName = "2.5.29.17";
  const string CommonName = "2.5.4.3";
}
