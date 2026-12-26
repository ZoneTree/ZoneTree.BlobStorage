using System.Collections.Concurrent;
using System.Collections.Immutable;
using PureGate.Socket.Transport;

namespace ZoneTree.BlobStorage.Server;

/// <summary>Credential lookup reads a snapshot. Registration rechecks the login
/// identity under the account writer gate before admitting a connection.</summary>
internal sealed class BlobUsers(BlobDatabase database, IEnumerable<ZoneTreeBlobUser> users, bool persist,
    ConnectionCounts counts, ZoneTreeBlobUser anonymous = null)
{
  internal ZoneTreeBlobUser Anonymous { get; } = anonymous;
  readonly AsyncGate gate = new();
  volatile ImmutableDictionary<string, ZoneTreeBlobUser> logins = users.ToImmutableDictionary(u => u.Name, StringComparer.Ordinal);
  internal readonly ConcurrentDictionary<SocketPeer, BlobSession> Connections = new();
  volatile bool stopped;
  volatile bool draining;
  internal bool Draining => draining;

  // Drain must not queue behind an account change waiting for durable storage.
  internal void Seal() => draining = true;

  internal ZoneTreeBlobUser Find(string name, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    return !stopped && !draining && logins.TryGetValue(name ?? string.Empty, out var user) && !user.IsDisabled ? user : null;
  }

  internal async ValueTask RegisterAsync(SocketPeer peer, int maxUploads, CancellationToken token)
  {
    using var held = await gate.EnterAsync(token).ConfigureAwait(false);
    var identity = peer.RemoteNodeId;
    // Only the server authenticator can issue the anonymous identity, which has no name suffix.
    var user = identity == Anonymous?.Identity ? Anonymous : logins.GetValueOrDefault(ZoneTreeBlobUser.NameOf(identity) ?? string.Empty);
    if (stopped || draining || user == null || user.IsDisabled || !identity.AsSpan(0, 32).SequenceEqual(user.Identity))
      throw new UnauthorizedAccessException("Login changed during authentication.");
    Connections[peer] = new BlobSession(user, maxUploads, peer);
    // Seal can race registration. Either the drain sees this connection in its
    // snapshot or we reject it here before PureGate starts dispatching work.
    if (draining)
    {
      Connections.TryRemove(peer, out _);
      throw new InvalidOperationException("The server is draining.");
    }
    counts.Open();
  }

  internal async Task StopAsync()
  {
    using var held = await gate.EnterAsync().ConfigureAwait(false);
    stopped = true;
  }

  void Authorize(BlobSession caller)
  {
    ObjectDisposedException.ThrowIf(stopped, this);
    // Only the in-process host has no remote session. Recheck under the writer gate.
    if (caller != null && (!caller.Admin || caller.User != logins.GetValueOrDefault(caller.Principal)))
      throw new UnauthorizedAccessException("Account management requires administrator access.");
  }

  internal async Task<IReadOnlyList<BlobUserInfo>> ListAsync(BlobSession caller, CancellationToken token)
  {
    ImmutableDictionary<string, ZoneTreeBlobUser> snapshot;
    using (await gate.EnterAsync(token).ConfigureAwait(false))
    {
      Authorize(caller);
      snapshot = logins;
    }
    return snapshot.Values.OrderBy(u => u.Name, StringComparer.Ordinal)
        .Select(u => new BlobUserInfo(u.Name, u.IsAdmin, u.CanCreate, u.IsDisabled) { IsCertificateOnly = u.IsCertificateOnly, CanBackUp = u.CanBackUp }).ToArray();
  }

  // Offline recovery runs under the same exclusive storage lock as initialization.
  internal static Task ResetOfflineAsync(BlobMetadata metadata, string name, string password, bool? canCreate, bool? canBackUp = null)
  {
    var damaged = false;
    var accounts = metadata.ReadUsers(_ => damaged = true);
    // If the last administrator may be a damaged login, the one set here takes over.
    var takesOver = !accounts.Any(u => u.IsAdmin && !u.IsDisabled);
    if (takesOver && !damaged)
      throw new InvalidOperationException("Initialize the first administrator with ZoneTreeBlobServer.InitializeAsync.");
    var old = accounts.FirstOrDefault(u => u.Name == name);
    var grants = new BlobUserPermissions
    {
      IsAdmin = takesOver || (old?.IsAdmin ?? false),
      CanCreate = canCreate ?? old?.CanCreate ?? false,
      CanBackUp = canBackUp ?? old?.CanBackUp ?? false
    };
    var change = UserChange.WithPassword(old == null ? UserAction.Create : UserAction.Password, name, password, grants);
    return metadata.SetUserAsync(Apply(change, old));
  }

  static ZoneTreeBlobUser Apply(UserChange change, ZoneTreeBlobUser old)
  {
    var creating = change.Action is UserAction.Create or UserAction.CreateCertificate;
    if (creating && old != null)
      throw new InvalidOperationException("The user already exists.");
    if (!creating && old == null)
      throw new InvalidOperationException("The user does not exist.");
    if (change.Action == UserAction.Delete)
      return null;
    if (!Enum.IsDefined(change.Action))
      throw new ArgumentException("Unknown account operation.");

    var credential = old?.Credential;
    if ((change.Action is UserAction.Password or UserAction.Create) &&
        !Scram.TryParseVerifier(change.Verifier, out credential))
      throw new ArgumentException("Invalid SCRAM credential.");
    var disabled = change.Action switch
    {
      UserAction.Disable => true,
      UserAction.Enable => false,
      _ => old?.IsDisabled ?? false
    };
    return new(change.Name, credential, change.Grants?.IsAdmin ?? old.IsAdmin, change.Grants?.CanCreate ?? old.CanCreate,
        change.Grants?.CanBackUp ?? old.CanBackUp, disabled);
  }

  internal async Task<bool> ChangeAsync(BlobSession caller, UserChange change, CancellationToken token)
  {
    List<SocketPeer> close = [];
    var closeCaller = false;
    using (await gate.EnterAsync(token).ConfigureAwait(false))
    {
      Authorize(caller);
      ArgumentException.ThrowIfNullOrWhiteSpace(change.Name);
      var old = logins.GetValueOrDefault(change.Name);
      var updated = Apply(change, old);
      if (old is { IsAdmin: true, IsDisabled: false } && updated is not { IsAdmin: true, IsDisabled: false } &&
          !logins.Values.Any(u => u != old && u.IsAdmin && !u.IsDisabled))
        throw new InvalidOperationException("Keep at least one enabled administrator.");

      // Once a mutation starts, finish its WAL sync even if the caller disconnects.
      var revoke = change.Action is UserAction.Password or UserAction.Disable or UserAction.Delete or UserAction.Disconnect;
      if (updated != null && persist && change.Action != UserAction.Disconnect)
        await database.Metadata.SetUserAsync(updated).ConfigureAwait(false);
      foreach (var (peer, session) in Connections)
      {
        if (session.Principal != change.Name || !session.TryUpdate(old, revoke ? null : updated) || !revoke)
          continue;
        if (session == caller)
          closeCaller = true;
        else
          close.Add(peer);
      }
      if (updated == null)
      {
        await database.DeleteUserAsync(change.Name, persist).ConfigureAwait(false);
        logins = logins.Remove(change.Name);
      }
      else
        logins = logins.SetItem(change.Name, updated);
    }

    // Authorization is already revoked. Never hold the account gate over socket I/O.
    await Task.WhenAll(close.Select(peer => peer.CloseGracefullyAsync().AsTask())).ConfigureAwait(false);
    return closeCaller;
  }
}
