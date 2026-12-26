using System.Security.Cryptography;
using System.Text;
using PureGate.Socket.Protocol;
using PureGate.Socket.Security;
using ZoneTree.BlobStorage.Protocol;

namespace ZoneTree.BlobStorage.Server;

/// <summary>
/// The server side of SCRAM-SHA-256 in PureGate.Socket's handshake (see <see cref="Scram"/>). Stateless: each step
/// gets the messages before it, and finds the user again. An unknown user gets a challenge of the same shape as a
/// known one, with a salt derived from the name, and fails at the proof like a wrong password: the handshake does
/// not reveal which users exist. The server's signature goes with ready, only after the proof passed.
/// </summary>
sealed class ScramServerAuthenticator(BlobUsers users, bool certificateLogins = false,
    bool peerLogins = false, ScramServerAuthenticator shared = null) : ISocketAuthenticator
{
  readonly byte[] unknownKey = shared?.unknownKey ?? RandomNumberGenerator.GetBytes(32);
  readonly LoginBackoff backoff = shared?.backoff ?? new();

  public ValueTask<SocketHandshakeHello> CreateHelloAsync(string localNodeId, int protocolVersion, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public ValueTask<SocketHandshakeChallenge> CreateChallengeAsync(string localNodeId, SocketHandshakeHello remoteHello, CancellationToken cancellationToken)
  {
    if (remoteHello.NodeId == WireBlobs.AnonymousNode)
      return NoSocketAuthenticator.Shared.CreateChallengeAsync(localNodeId, remoteHello, cancellationToken);
    var user = users.Find(remoteHello.NodeId, cancellationToken);
    var signature = user is { IsCertificateOnly: false }
        ? Scram.ChallengeSignature(user.Credential)
        : $"s={Convert.ToBase64String(HMACSHA256.HashData(unknownKey, Encoding.UTF8.GetBytes(remoteHello.NodeId ?? string.Empty))[..16])},i={Scram.DefaultIterations}";
    return ValueTask.FromResult(new SocketHandshakeChallenge(remoteHello.Version, localNodeId, Scram.NewNonce(), signature));
  }

  public ValueTask<SocketAuthenticationResult> AuthenticateChallengeAsync(SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public ValueTask<SocketHandshakeProof> CreateProofAsync(string localNodeId, SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public async ValueTask<SocketAuthenticationResult> AuthenticateProofAsync(SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken)
  {
    var name = remoteHello.NodeId ?? string.Empty;
    if (name == WireBlobs.AnonymousNode)
      return !peerLogins && users.Anonymous is { } anonymous && remoteProof is { Signature: "", NodeId: WireBlobs.AnonymousNode }
          ? SocketAuthenticationResult.Success(anonymous.Identity)
          : SocketAuthenticationResult.Failed("Anonymous access is disabled.");
    // PureGate checks the OS identity or certificate against this same identity
    // before sending ready. A password account still needs SCRAM over TLS.
    if (string.IsNullOrEmpty(remoteProof?.Signature))
    {
      var login = users.Find(name, cancellationToken);
      return login != null && !string.IsNullOrEmpty(remoteHello.Nonce) &&
          (login.IsCertificateOnly ? certificateLogins : peerLogins)
          ? SocketAuthenticationResult.Success(login.Identity + name)
          : SocketAuthenticationResult.Failed("authentication failed");
    }
    // A password guess takes its turn, as the name's failures allow.
    if (!await backoff.WaitTurnAsync(name, cancellationToken).ConfigureAwait(false))
      return SocketAuthenticationResult.Failed("authentication failed");
    var user = users.Find(name, cancellationToken);
    if (user is { IsCertificateOnly: false } && !string.IsNullOrEmpty(remoteHello.Nonce)
        && Scram.VerifyProof(user.Credential, Scram.AuthMessage(user.Name, remoteHello.Nonce, localChallenge.Nonce, localChallenge.Signature), remoteProof?.Signature))
    {
      backoff.Succeeded(name);
      return SocketAuthenticationResult.Success(user.Identity + user.Name);
    }
    backoff.Failed(name);
    return SocketAuthenticationResult.Failed("authentication failed");
  }

  public ValueTask<SocketHandshakeCompletion> CreateCompletionAsync(string localNodeId, SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken)
  {
    var user = users.Find(remoteHello.NodeId, cancellationToken);
    if (user?.Credential == null || string.IsNullOrEmpty(remoteProof?.Signature))
      return default;
    var message = Scram.AuthMessage(user.Name, remoteHello.Nonce, localChallenge.Nonce, localChallenge.Signature);
    return ValueTask.FromResult(new SocketHandshakeCompletion(remoteHello.Version, localNodeId, Scram.ServerSignature(user.Credential.ServerKey, message)));
  }
}
