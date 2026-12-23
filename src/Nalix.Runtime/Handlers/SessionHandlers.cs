// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Injection;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Codec.ProtocolFrames;
using Nalix.Framework.Injection;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Internal.Sessions;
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

        if (context.Connection.IsDatagramSession())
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

        SecureSession secureSession = new(connection);
        if (secureSession.IsEstablished)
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
#pragma warning disable NALIX037 // One closure per session resume request, not per packet of an established session.
        using SessionScope scope = await s_sessionService.ConsumeAsync(
            packet.SessionToken,
            session => SessionResumeProof.IsRequestValid(session.Snapshot, packet.SessionToken, packet.Proof)).ConfigureAwait(false);
#pragma warning restore NALIX037
        SessionEntry? session = scope.Value;
        if (session == null)
        {
            await HandleFailureAsync(context, ProtocolReason.SESSION_EXPIRED).ConfigureAwait(false);
            return;
        }

        // Token was already consumed atomically by ConsumeAsync — no separate RemoveAsync needed.
        if (!secureSession.TryResume(session.Snapshot))
        {
            await HandleFailureAsync(context, ProtocolReason.SESSION_EXPIRED).ConfigureAwait(false);
            return;
        }

        // The user's group membership left with the original connection; rejoin it so user-targeted sends reach this one.
        if (!string.IsNullOrEmpty(connection.UserId) &&
            InstanceManager.Instance.GetExistingInstance<IConnectionGroupRegistry>() is { } groups)
        {
            await groups.MapToUserAsync(connection.UserId, connection).ConfigureAwait(false);
        }

        // The token is already consumed and the state restored; a store failure must not withhold the response.
        await SessionSaving.SaveIgnoringFailureAsync(s_sessionService, connection, "RT.SessionHandlers:Resume").ConfigureAwait(false);

        ulong newToken = connection.ConnectionId;
        Bytes32 responseProof = SessionResumeProof.ComputeResponse(session.Snapshot, newToken);

        using PacketScope<SessionResume> lease = PacketFactory<SessionResume>.Acquire();
        SessionResume ack = lease.Value;
        ack.Initialize(
            stage: SessionResumeStage.RESPONSE,
            sessionToken: newToken,
            reason: ProtocolReason.NONE,
            proof: responseProof,
            flags: packet.Flags);

        // The response proof is a MAC over the new token, so it must not be readable on the wire either.
        // The client already holds the restored session key and decrypts the response with it.
        await context.Sender.SendAsync(ack, forceEncrypt: true).ConfigureAwait(false);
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
