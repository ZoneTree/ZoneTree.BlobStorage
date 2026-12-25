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
sealed class ScramServerAuthenticator(BlobUsers users) : ISocketAuthenticator
{
  readonly byte[] unknownKey = RandomNumberGenerator.GetBytes(32);
  readonly LoginBackoff backoff = new();

  public ValueTask<SocketHandshakeHello> CreateHelloAsync(string localNodeId, int protocolVersion, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public async ValueTask<SocketHandshakeChallenge> CreateChallengeAsync(string localNodeId, SocketHandshakeHello remoteHello, CancellationToken cancellationToken)
  {
    var user = await users.FindAsync(remoteHello.NodeId, cancellationToken).ConfigureAwait(false);
    var signature = user != null
        ? Scram.ChallengeSignature(user.Credential)
        : $"s={Convert.ToBase64String(HMACSHA256.HashData(unknownKey, Encoding.UTF8.GetBytes(remoteHello.NodeId ?? string.Empty))[..16])},i={Scram.DefaultIterations}";
    return new SocketHandshakeChallenge(remoteHello.Version, localNodeId, Scram.NewNonce(), signature);
  }

  public ValueTask<SocketAuthenticationResult> AuthenticateChallengeAsync(SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public ValueTask<SocketHandshakeProof> CreateProofAsync(string localNodeId, SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public async ValueTask<SocketAuthenticationResult> AuthenticateProofAsync(SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken)
  {
    var name = remoteHello.NodeId ?? string.Empty;
    // A password guess takes its turn, as the name's failures allow.
    if (!await backoff.WaitTurnAsync(name, cancellationToken).ConfigureAwait(false))
      return SocketAuthenticationResult.Failed("authentication failed");
    var user = await users.FindAsync(name, cancellationToken).ConfigureAwait(false);
    if (user != null && !string.IsNullOrEmpty(remoteHello.Nonce)
        && Scram.VerifyProof(user.Credential, Scram.AuthMessage(user.Name, remoteHello.Nonce, localChallenge.Nonce, localChallenge.Signature), remoteProof?.Signature))
    {
      backoff.Succeeded(name);
      return SocketAuthenticationResult.Success(user.Identity + user.Name);
    }
    backoff.Failed(name);
    return SocketAuthenticationResult.Failed("authentication failed");
  }

  public async ValueTask<SocketHandshakeCompletion> CreateCompletionAsync(string localNodeId, SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken)
  {
    var user = await users.FindAsync(remoteHello.NodeId, cancellationToken).ConfigureAwait(false);
    if (user == null)
      return null;
    var message = Scram.AuthMessage(user.Name, remoteHello.Nonce, localChallenge.Nonce, localChallenge.Signature);
    return new SocketHandshakeCompletion(remoteHello.Version, localNodeId, Scram.ServerSignature(user.Credential.ServerKey, message));
  }
}
