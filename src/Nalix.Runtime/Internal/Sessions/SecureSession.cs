// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Runtime.Extensions;

namespace Nalix.Runtime.Internal.Sessions;

/// <summary>
/// The secure session of a connection: the only place that changes its key, cipher suite, sequence counters and
/// handshake state, and that raises its level for the handshake and proof-of-work stages.
/// </summary>
/// <remarks>
/// A view over the connection, which holds the state itself, so creating one allocates nothing. Handlers read and
/// check the packet, call one of the transitions here, then reply.
/// </remarks>
/// <param name="connection">The connection whose session is viewed.</param>
internal readonly struct SecureSession(IConnection connection)
{
    private readonly IConnection _connection = connection;

    #region Properties

    /// <summary>
    /// Gets a value indicating whether the handshake (or a resume) completed on this connection.
    /// </summary>
    internal bool IsEstablished => _connection.GetRuntimeState().HandshakeEstablished;

    /// <summary>
    /// Gets a value indicating whether the connection needs no (further) proof of work.
    /// </summary>
    internal bool IsProofOfWorkVerified => _connection.Level >= PermissionLevel.POW_VERIFIED;

    #endregion Properties

    #region Handshake

    /// <summary>
    /// Raises the connection to the proof-of-work level. A connection that is already past it keeps its level.
    /// </summary>
    internal void GrantProofOfWork()
    {
        if (!this.IsProofOfWorkVerified)
        {
            _connection.Level = PermissionLevel.POW_VERIFIED;
        }
    }

    /// <summary>
    /// Installs the key agreed by the handshake. <see cref="CompleteHandshake"/> must follow.
    /// </summary>
    /// <param name="sessionKey">The derived session key.</param>
    internal void InstallKey(Bytes32 sessionKey)
    {
        _connection.Secret = sessionKey;
        _connection.Algorithm = CipherSuiteType.Chacha20Poly1305;

        // A new key starts a new session: both directions restart at 0, as the client's do (and as on rekey).
        // Without this, receive progress made before the key would reject the session's first frames as replays.
        this.ResetSequences();
    }

    /// <summary>
    /// Commits the handshake once the key is installed: the connection reaches at least
    /// <see cref="PermissionLevel.ESTABLISHED"/> and gets its configured idle timeout back.
    /// </summary>
    internal void CompleteHandshake()
    {
        if (_connection.Level < PermissionLevel.ESTABLISHED)
        {
            _connection.Level = PermissionLevel.ESTABLISHED;
        }

        _connection.GetRuntimeState().HandshakeEstablished = true;
        _connection.RestoreIdleTimeoutAfterHandshake();
    }

    /// <summary>
    /// Marks a datagram session established: it inherits the completed handshake of the stream connection that
    /// requested its ticket.
    /// </summary>
    internal void InheritHandshake() => _connection.GetRuntimeState().HandshakeEstablished = true;

    #endregion Handshake

    #region Key and Cipher Changes

    /// <summary>
    /// Tells whether a client may switch an established session to the given suite.
    /// </summary>
    /// <remarks>
    /// Only authenticated (AEAD) suites may be negotiated: the plain stream ciphers carry no integrity protection and
    /// the AEAD envelope engine rejects them, so accepting one would only weaken or break the session.
    /// </remarks>
    /// <param name="suite">The requested suite.</param>
    internal static bool IsNegotiableCipher(CipherSuiteType suite)
        => suite is CipherSuiteType.Chacha20Poly1305 or CipherSuiteType.Salsa20Poly1305;

    /// <summary>
    /// Replaces the session key with the next one of the ratchet. The caller must hold the transport's send lock and
    /// send the acknowledgement before releasing it.
    /// </summary>
    internal void Rekey()
    {
        // Apply the new secret using HKDF Ratcheting
        _connection.Secret = HandshakeX25519.DeriveRekeySecret(_connection.Secret);

        // Reset the sequence counters to prevent overflow
        this.ResetSequences();
    }

    /// <summary>
    /// Switches the cipher suite; key and sequence counters are kept. The caller must hold the transport's send lock
    /// and send the acknowledgement before releasing it.
    /// </summary>
    /// <param name="suite">A suite accepted by <see cref="IsNegotiableCipher"/>.</param>
    internal void ChangeCipher(CipherSuiteType suite) => _connection.Algorithm = suite;

    private void ResetSequences()
    {
        _connection.Transport.SendSequence.Reset();
        _connection.Transport.ReceiveSequence.Reset();
    }

    #endregion Key and Cipher Changes

    #region Resume

    /// <summary>
    /// Continues a stored session on this connection, taking it over from its original connection when that one is
    /// still open. The caller must have consumed the session's token.
    /// </summary>
    /// <param name="snapshot">The stored session.</param>
    /// <returns>
    /// <see langword="false"/> when the original connection closed during the takeover; this connection is unchanged.
    /// </returns>
    internal bool TryResume(SessionSnapshot snapshot)
    {
        if (!this.TryTakeOverLiveConnection(snapshot.SessionToken, out uint liveSendSequence, out uint liveReceiveSequence, out LiveSessionState? live))
        {
            return false;
        }

        this.RestoreSnapshot(snapshot);
        if (live is { } liveState)
        {
            this.ApplyLiveState(liveState);
        }

        _connection.RestoreIdleTimeoutAfterHandshake();

        // The session key is restored from the snapshot, so the sequence state must be restored with it.
        // Restarting at 0 would let frames recorded before the resume pass the receive check again.
        ConnectionSequenceState seqState = _connection.GetSequenceState();
        _connection.Transport.SendSequence.Reset(Math.Max(seqState.TcpSendSequence, liveSendSequence));
        RestoreReceiveSequence(_connection.Transport.ReceiveSequence, Math.Max(seqState.TcpReceiveSequence, liveReceiveSequence));
        return true;
    }

    /// <summary>
    /// Moves the session off its original connection when that connection is still open.
    /// </summary>
    /// <remarks>
    /// The stored snapshot is only as new as its last save (for example the one made at handshake), while the original
    /// connection keeps exchanging frames under the same key. Its live counters are newer and the resume must continue
    /// from them, or frames it already accepted would pass the receive check again; it is then closed so the key is
    /// used by one connection only.
    /// </remarks>
    /// <returns><see langword="false"/> when the original connection closed while its counters were read.</returns>
    private bool TryTakeOverLiveConnection(
        ulong sessionToken, out uint sendSequence, out uint receiveSequence, out LiveSessionState? live)
    {
        sendSequence = 0;
        receiveSequence = 0;
        live = null;

        IConnection? original = _connection.GetHub()?.GetConnection(sessionToken);
        if (original is null || ReferenceEquals(original, _connection) || original.IsDisposed)
        {
            return true;
        }

        try
        {
            sendSequence = original.Transport.SendSequence.Current();
            receiveSequence = original.Transport.ReceiveSequence.Current();

            // The same holds for what the application set on it since that save: a login (Level, UserId) or its
            // attributes. Without them the resumed connection would fall back to the handshake-time state.
            List<KeyValuePair<AttributeKey, object>> attributes = [];
            foreach (KeyValuePair<AttributeKey, object> attribute in original.Attributes)
            {
                if (attribute.Key != ConnectionAttributes.SequenceState &&
                    attribute.Key != ConnectionAttributes.RuntimeState &&
                    attribute.Key != ConnectionAttributes.OwnerHub)
                {
                    attributes.Add(attribute);
                }
            }

            live = new LiveSessionState(original.Level, original.UserId, attributes);

            // The session moved: closing the original must not save it again under its old token.
            original.GetRuntimeState().HandshakeEstablished = false;
        }
        catch (ObjectDisposedException)
        {
            // It closed meanwhile and its newest counters went with it; the snapshot alone may be stale.
            return false;
        }

        original.Disconnect("Session resumed on another connection.");
        return true;
    }

    /// <summary>
    /// Restores the saved session snapshot onto the connection.
    /// </summary>
    private void RestoreSnapshot(SessionSnapshot snapshot)
    {
        _connection.Level = snapshot.Level;
        _connection.UserId = snapshot.UserId;
        _connection.Secret = snapshot.Secret;
        _connection.Algorithm = snapshot.Algorithm;

        if (snapshot.Attributes is not null)
        {
            foreach (KeyValuePair<AttributeKey, object> attribute in snapshot.Attributes)
            {
                _connection.Attributes[attribute.Key] = attribute.Value;
            }
        }

        _connection.GetRuntimeState().HandshakeEstablished = true;
    }

    /// <summary>
    /// Applies the state taken from a still-open original connection over the restored snapshot.
    /// </summary>
    private void ApplyLiveState(LiveSessionState live)
    {
        _connection.Level = live.Level;
        _connection.UserId = live.UserId;
        foreach (KeyValuePair<AttributeKey, object> attribute in live.Attributes)
        {
            _connection.Attributes[attribute.Key] = attribute.Value;
        }
    }

    /// <summary>
    /// Restores a receive counter to the last accepted sequence and marks the reorder window below it as already seen.
    /// </summary>
    /// <param name="counter">The receive counter to restore.</param>
    /// <param name="lastAccepted">The last sequence accepted before the session was saved.</param>
    private static void RestoreReceiveSequence(ISequenceCounter counter, uint lastAccepted)
    {
        counter.Reset(lastAccepted);

        // Reset clears the reorder bitmap, which would let replayed frames inside the TCP window pass again.
        // Re-mark the 32 slots at and below lastAccepted as seen; the counter tracks at most 32 slots.
        for (uint back = 0; back < 32 && back < lastAccepted; back++)
        {
            counter.UpdateTo(lastAccepted - back);
        }
    }

    /// <summary>The application state of a still-open original connection at the moment the resume takes it over.</summary>
    private readonly record struct LiveSessionState(PermissionLevel Level, string? UserId, List<KeyValuePair<AttributeKey, object>> Attributes);

    #endregion Resume
}
