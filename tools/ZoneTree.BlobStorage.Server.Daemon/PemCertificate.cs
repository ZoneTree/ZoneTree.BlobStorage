using System.Security.Cryptography.X509Certificates;

namespace ZoneTree.BlobStorage.Server.Daemon;

internal static class PemCertificate
{
  /// <summary>Loads a certificate and its key for TLS.</summary>
  /// <param name="certificate">The PEM file with the certificate.</param>
  /// <param name="key">The PEM file with the key, which can be the same.</param>
  internal static X509Certificate2 Load(string certificate, string key)
  {
    var pem = X509Certificate2.CreateFromPemFile(certificate, key);
    if (!OperatingSystem.IsWindows())
      return pem;
    // The TLS of Windows cannot use a key that is only in this process, as that of a PEM file is.
    using (pem)
      return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
  }
}
