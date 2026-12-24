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
    /// <param name="service">The service the session is stored with.</param>
    /// <param name="entry">
    /// What this process knows about the token; set here when the original connection is only known to the hub.
    /// </param>
    /// <returns>This connection is changed only when the result is <see cref="ResumeOutcome.Resumed"/>.</returns>
    internal ResumeOutcome TryResume(SessionSnapshot snapshot, ISessionService service, ref SessionLedger.Entry? entry)
    {
        ResumeOutcome outcome = this.TryTakeOverLiveConnection(snapshot.SessionToken, service, ref entry, out SessionLedger.LiveState? live);
        if (outcome == ResumeOutcome.Resumed)
        {
            this.Resume(snapshot, live);
        }

        return outcome;
    }

    /// <summary>
    /// Continues a session from the copy saved as its original connection closed.
    /// </summary>
    /// <param name="snapshot">The stored session.</param>
    internal void ResumeClosed(SessionSnapshot snapshot) => this.Resume(snapshot, live: null);

    private void Resume(SessionSnapshot snapshot, SessionLedger.LiveState? live)
    {
        this.RestoreSnapshot(snapshot);
        if (live is not null)
        {
            this.ApplyLiveState(live);
        }

        _connection.RestoreIdleTimeoutAfterHandshake();

        // The session key is restored from the snapshot, so the sequence state must be restored with it.
        // Restarting at 0 would let frames recorded before the resume pass the receive check again.
        ConnectionSequenceState seqState = _connection.GetSequenceState();
        _connection.Transport.SendSequence.Reset(Math.Max(seqState.TcpSendSequence, live?.SendSequence ?? 0));
        RestoreReceiveSequence(_connection.Transport.ReceiveSequence, Math.Max(seqState.TcpReceiveSequence, live?.ReceiveSequence ?? 0));
    }

    /// <summary>
    /// Moves the session off its original connection when that connection is still open.
    /// </summary>
    /// <remarks>
    /// The stored snapshot is only as new as its last save (for example the one made at handshake), while the original
    /// connection keeps exchanging frames under the same key. Its live counters are newer and the resume must continue
    /// from them, or frames it already accepted would pass the receive check again; it is then closed so the key is
    /// used by one connection only. A connection that is already closing carries its state over through its final save
    /// instead (<see cref="ResumeOutcome.Closing"/>).
    /// </remarks>
    private ResumeOutcome TryTakeOverLiveConnection(
        ulong sessionToken, ISessionService service, ref SessionLedger.Entry? entry, out SessionLedger.LiveState? live)
    {
        live = null;

        // The entry finds a connection the hub has already dropped but that has not finished closing.
        IConnection? original = entry is null ? _connection.GetHub()?.GetConnection(sessionToken) : entry.Connection;
        if (original is null)
        {
            // No connection in this process: the stored copy is all there is.
            if (entry is null)
            {
                return ResumeOutcome.Resumed;
            }

            return entry.State.SessionOwner == SessionOwner.Closing ? ResumeOutcome.Closing : ResumeOutcome.Refused;
        }

        if (ReferenceEquals(original, _connection) || (entry is null && original.IsDisposed))
        {
            return ResumeOutcome.Resumed;
        }

        bool gone = false;
        try
        {
            entry ??= SessionLedger.GetOrAdd(original, service);
            SessionOwner owner = entry.ClaimMoved();
            if (owner != SessionOwner.Moved)
            {
                return owner == SessionOwner.Closing ? ResumeOutcome.Closing : ResumeOutcome.Refused;
            }

            // The session moved: closing the original must not save it again under its old token.
            entry.State.HandshakeEstablished = false;

            // What the application set on it since the last save (a login, its attributes) moves with the counters.
            live = SessionLedger.LiveState.Capture(original);

            // A connection that was destroyed while it was read may have read as empty.
            if (original.IsDisposed)
            {
                live = null;
            }
        }
        catch (ObjectDisposedException)
        {
            // It closed meanwhile; what its close captured is all that is left of it.
            live = null;
            gone = true;
        }

        if (!gone)
        {
            original.Disconnect("Session resumed on another connection.");
        }

        // Closing it captured its state once more, with whatever it exchanged since the read above.
        if (entry?.StateAtClose is { } last)
        {
            live = live is null
                ? last
                : last with
                {
                    SendSequence = Math.Max(last.SendSequence, live.SendSequence),
                    ReceiveSequence = Math.Max(last.ReceiveSequence, live.ReceiveSequence),
                };
        }

        // Without it the newest counters are gone, and the snapshot alone may be stale.
        return live is null ? ResumeOutcome.Refused : ResumeOutcome.Resumed;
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
    private void ApplyLiveState(SessionLedger.LiveState live)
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

    #endregion Resume
}

/// <summary>The result of an attempt to continue a session on a connection.</summary>
internal enum ResumeOutcome
{
    /// <summary>The session continues on this connection.</summary>
    Resumed,

    /// <summary>The original connection is closing: its final save holds the session.</summary>
    Closing,

    /// <summary>The newest state of the session cannot be had.</summary>
    Refused,
}
