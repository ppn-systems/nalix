// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Injection;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security.Hashing;
using Nalix.Environment.Time;
using Nalix.Framework.Injection;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Sessions;

namespace Nalix.Runtime.Handlers;

/// <summary>
/// Handles dedicated session resume packets.
/// </summary>
[PacketHandler("Nalix.Session")]
public static partial class SessionHandlers
{
    [Inject]
    private static ISessionService s_sessionService = null!;

    /// <summary>
    /// Domain-separation label prefixed to the message of the session resume RESPONSE proof.
    /// Must match <c>ResumeResponseProofLabel</c> in <c>Nalix.SDK.Transport.Extensions.ResumeExtensions</c>.
    /// </summary>
    private static ReadOnlySpan<byte> ResumeResponseProofLabel => "nalix.resume.response"u8;

    /// <summary>
    /// Handles a session resume request and restores the connection state when the token is valid.
    /// </summary>
    /// <param name="context">The typed packet context for the incoming session signal.</param>
    /// <returns>The acknowledgement signal when the resume succeeds; otherwise <see langword="null"/> after disconnecting.</returns>
    [ReservedOpcodePermitted]
    [PacketEncryption(false)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(ProtocolOpCode.SESSION_SIGNAL)]
    public static async ValueTask HandleAsync(IPacketContext<SessionResume> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Connection.Transport is IDatagramTransport)
        {
            // Session control runs on the stream connection only, not on datagram sessions.
            return;
        }

        IConnection connection = context.Connection;

        if (s_sessionService is null)
        {
            await HandleFailureAsync(context, ProtocolReason.SERVICE_UNAVAILABLE).ConfigureAwait(false);
            return;
        }

        if (connection.GetRuntimeState().HandshakeEstablished)
        {
            await HandleFailureAsync(context, ProtocolReason.STATE_VIOLATION).ConfigureAwait(false);
            return;
        }

        SessionResume packet = context.Packet;

        if (!packet.Validate(out string? reason))
        {
            await HandleFailureAsync(context, ProtocolReason.MALFORMED_PACKET).ConfigureAwait(false);
            return;
        }

        if (packet.Stage != SessionResumeStage.REQUEST)
        {
            return;
        }

        // SEC-33: Atomically consume the token only after SEC-16 proof validation succeeds.
        // Two parallel valid requests with the same token: only one predicate-accepted remove wins.
        // Invalid proofs must not remove the entry, otherwise an observer could burn a resume token.
        using SessionScope scope = await s_sessionService.ConsumeAsync(
            packet.SessionToken,
            session => IsResumeProofValid(session, packet.SessionToken, packet.Proof)).ConfigureAwait(false);
        SessionEntry? session = scope.Value;
        if (session == null)
        {
            await HandleFailureAsync(context, ProtocolReason.SESSION_EXPIRED).ConfigureAwait(false);
            return;
        }

        if (!TryTakeOverLiveConnection(connection, session.Snapshot.SessionToken, out uint liveSendSequence, out uint liveReceiveSequence, out LiveSessionState? live))
        {
            await HandleFailureAsync(context, ProtocolReason.SESSION_EXPIRED).ConfigureAwait(false);
            return;
        }

        // Token was already consumed atomically by ConsumeAsync — no separate RemoveAsync needed.
        RestoreSessionSnapshot(connection, session);
        if (live is { } liveState)
        {
            APPLY_LIVE_STATE(connection, liveState);
        }
        connection.GetRuntimeState().HandshakeEstablished = true;
        connection.RestoreIdleTimeoutAfterHandshake();

        // The session key is restored from the snapshot, so the sequence state must be restored with it.
        // Restarting at 0 would let frames recorded before the resume pass the receive check again.
        ConnectionSequenceState seqState = connection.GetSequenceState();
        connection.Transport.SendSequence.Reset(Math.Max(seqState.TcpSendSequence, liveSendSequence));
        RestoreReceiveSequence(connection.Transport.ReceiveSequence, Math.Max(seqState.TcpReceiveSequence, liveReceiveSequence));

        // The user's group membership left with the original connection; rejoin it so user-targeted sends reach this one.
        if (!string.IsNullOrEmpty(connection.UserId) &&
            InstanceManager.Instance.GetExistingInstance<IConnectionGroupRegistry>() is { } groups)
        {
            await groups.MapToUserAsync(connection.UserId, connection).ConfigureAwait(false);
        }

        // The token is already consumed and the state restored; a store failure must not withhold the response.
        await SessionSaving.SaveIgnoringFailureAsync(s_sessionService, connection, "RT.SessionHandlers:Resume").ConfigureAwait(false);

        ulong newToken = connection.ConnectionId;

        // The response proof is HMAC-Keccak256(Secret, label || NewToken || TimeWindow). The label keeps it apart from
        // a request proof, so a client's own request proof cannot be reflected back to it as a resume response.
        ReadOnlySpan<byte> label = ResumeResponseProofLabel;
        Span<byte> responseMessageBytes = stackalloc byte[ResumeResponseProofLabel.Length + 16];
        label.CopyTo(responseMessageBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(responseMessageBytes[label.Length..], newToken);
        BinaryPrimitives.WriteInt64LittleEndian(responseMessageBytes[(label.Length + 8)..], Clock.UnixSecondsNow() / 30);
        Span<byte> responseProofBytes = stackalloc byte[32];
        HmacKeccak256.Compute(session.Snapshot.Secret.AsSpan(), responseMessageBytes, responseProofBytes);

        using PacketScope<SessionResume> lease = PacketFactory<SessionResume>.Acquire();
        SessionResume ack = lease.Value;
        ack.Initialize(
            stage: SessionResumeStage.RESPONSE,
            sessionToken: newToken,
            reason: ProtocolReason.NONE,
            proof: new Bytes32(responseProofBytes),
            flags: packet.Flags);

        // The response proof is a MAC over the new token, so it must not be readable on the wire either.
        // The client already holds the restored session key and decrypts the response with it.
        await context.Sender.SendAsync(ack, forceEncrypt: true).ConfigureAwait(false);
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
    private static bool TryTakeOverLiveConnection(
        IConnection connection, ulong sessionToken, out uint sendSequence, out uint receiveSequence, out LiveSessionState? live)
    {
        sendSequence = 0;
        receiveSequence = 0;
        live = null;

        IConnection? original = connection.GetHub()?.GetConnection(sessionToken);
        if (original is null || ReferenceEquals(original, connection) || original.IsDisposed)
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
    /// Applies the state taken from a still-open original connection over the restored snapshot.
    /// </summary>
    private static void APPLY_LIVE_STATE(IConnection connection, LiveSessionState live)
    {
        connection.Level = live.Level;
        connection.UserId = live.UserId;
        foreach (KeyValuePair<AttributeKey, object> attribute in live.Attributes)
        {
            connection.Attributes[attribute.Key] = attribute.Value;
        }
    }

    /// <summary>The application state of a still-open original connection at the moment the resume takes it over.</summary>
    private readonly record struct LiveSessionState(PermissionLevel Level, string? UserId, List<KeyValuePair<AttributeKey, object>> Attributes);

    private static bool IsResumeProofValid(SessionEntry session, ulong sessionToken, Bytes32 proof)
    {
        // The response is encrypted under the restored session, which needs a negotiated cipher suite.
        if (session.Snapshot.Secret.IsZero || session.Snapshot.Algorithm == CipherSuiteType.None)
        {
            return false;
        }

        Span<byte> messageBytes = stackalloc byte[16];
        Span<byte> expectedProofBytes = stackalloc byte[32];

        BinaryPrimitives.WriteUInt64LittleEndian(messageBytes, sessionToken);

        long currentWindow = Clock.UnixSecondsNow() / 30;

        // SEC-16: Validate proof-of-possession (MAC) using the stored session secret and sliding window.
        // We compute HMAC-Keccak256(Secret, SessionToken || TimeWindow) for t-1, t, t+1.
        for (long w = currentWindow - 1; w <= currentWindow + 1; w++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(messageBytes[8..], w);
            HmacKeccak256.Compute(session.Snapshot.Secret.AsSpan(), messageBytes, expectedProofBytes);

            if (proof == new Bytes32(expectedProofBytes))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Restores the saved session snapshot onto the live connection before acknowledging resume.
    /// </summary>
    /// <param name="connection">The connection being resumed.</param>
    /// <param name="session">The stored session entry.</param>
    private static void RestoreSessionSnapshot(IConnection connection, SessionEntry session)
    {
        SessionSnapshot snapshot = session.Snapshot;

        connection.Level = snapshot.Level;
        connection.UserId = snapshot.UserId;
        connection.Secret = snapshot.Secret;
        connection.Algorithm = snapshot.Algorithm;

        if (snapshot.Attributes is not null)
        {
            foreach (KeyValuePair<AttributeKey, object> attribute in snapshot.Attributes)
            {
                connection.Attributes[attribute.Key] = attribute.Value;
            }
        }

        connection.GetRuntimeState().HandshakeEstablished = true;
    }

    /// <summary>
    /// Sends a failure acknowledgement and disconnects the connection.
    /// </summary>
    /// <param name="context">The connection to close.</param>
    /// <param name="reason">The failure reason to report.</param>
    private static async ValueTask HandleFailureAsync(IPacketContext<SessionResume> context, ProtocolReason reason)
    {
        using PacketScope<SessionResume> lease = PacketFactory<SessionResume>.Acquire();
        SessionResume ack = lease.Value;
        ack.Initialize(
            stage: SessionResumeStage.RESPONSE,
            sessionToken: default,
            reason: reason,
            flags: PacketFlags.SYSTEM);

        try
        {
            await context.Sender.SendAsync(ack).ConfigureAwait(false);
            await Task.Delay(50).ConfigureAwait(false);
        }
        finally
        {
            context.Connection.Disconnect($"Session resume rejected: {reason}");
        }
    }
}
