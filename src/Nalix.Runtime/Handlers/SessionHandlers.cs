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

        if (!packet.Validate(out _))
        {
            await HandleFailureAsync(context, ProtocolReason.MALFORMED_PACKET).ConfigureAwait(false);
            return;
        }

        if (packet.Stage != SessionResumeStage.REQUEST)
        {
            return;
        }

        // From here the request is one resume attempt: it is counted once, when it is decided.
        SessionService? counters = s_sessionService as SessionService;

        // What this process knows about the token: a connection that is still open or closing, or a save in flight.
        SessionLedger.Entry? entry = SessionLedger.Find(packet.SessionToken);
        SessionScope consumed;
        int version;
        bool isFinal;
        try
        {
            (consumed, version, isFinal) = await ConsumeAsync(entry, packet.SessionToken, packet.Proof).ConfigureAwait(false);
        }
        catch
        {
            counters?.CountResume(succeeded: false);
            throw;
        }

        using SessionScope scope = consumed;
        SessionEntry? session = scope.Value;
        if (session == null)
        {
            counters?.CountResume(succeeded: false);
            await HandleFailureAsync(context, ProtocolReason.SESSION_EXPIRED).ConfigureAwait(false);
            return;
        }

        // ConsumeAsync removed the stored copy atomically; the ledger entry is retired once the session is restored.
        ResumeOutcome outcome = ResumeOutcome.Refused;
        SessionScope closedScope = default;
        try
        {
            if (isFinal)
            {
                // The consumed copy is the one saved as the original connection closed.
                secureSession.ResumeClosed(session.Snapshot);
                outcome = ResumeOutcome.Resumed;
            }
            else
            {
                outcome = secureSession.TryResume(session.Snapshot, s_sessionService, ref entry);
            }

            if (outcome == ResumeOutcome.Closing)
            {
                // The connection closed first: the copy saved as it closed replaces the older one consumed above.
                _ = entry!.TryUse();
                (closedScope, version, isFinal) = await ConsumeAsync(entry, packet.SessionToken, packet.Proof, used: true).ConfigureAwait(false);
                session = isFinal ? closedScope.Value : null;
                if (session is not null)
                {
                    secureSession.ResumeClosed(session.Snapshot);
                    outcome = ResumeOutcome.Resumed;
                }
            }
        }
        finally
        {
            counters?.CountResume(succeeded: outcome == ResumeOutcome.Resumed);

            // The token is single-use whether the session was resumed or refused: nothing stays stored under it.
            if (entry is not null)
            {
                await entry.RetireAsync(version).ConfigureAwait(false);
            }
        }

        using SessionScope closedCopy = closedScope;
        if (outcome != ResumeOutcome.Resumed || session is null)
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
    /// Consumes the stored session of a token once no save of it is in flight, if the proof matches it.
    /// </summary>
    /// <returns>
    /// The consumed session, the number of the last save completed before it was read, and whether it was read after
    /// the final save of its connection.
    /// </returns>
    private static async ValueTask<(SessionScope Scope, int Version, bool IsFinal)> ConsumeAsync(
        SessionLedger.Entry? entry, ulong sessionToken, Bytes32 proof, bool used = false)
    {
        if (entry is not null && !used && entry.IsUsed)
        {
            return default;
        }

        bool idle = true;
        bool reading = false;
        bool isFinal = false;
        if (entry is not null)
        {
            // A final save can start between the wait and the read; it is then waited for as well.
            do
            {
                idle = await entry.WaitForSavesAsync().ConfigureAwait(false);
                reading = entry.TryBeginRead(out isFinal);
            }
            while (idle && !reading);
        }

        // Whether this request holds the token. Only a valid proof claims it, and only one request can.
        bool claimed = used;
        int version = entry?.Version ?? 0;
        SessionScope scope;
        try
        {
            // Giving up on a save in flight: the proof is checked before the read, while the key is still at hand,
            // because that save may complete before the read answers.
            if (!claimed && !idle)
            {
                claimed = entry!.TryUseIfProvenBy(proof);
            }

            // SEC-33: Atomically consume the token only after SEC-16 proof validation succeeds.
            // Two parallel valid requests with the same token: only one predicate-accepted remove wins.
            // Invalid proofs must not remove the entry, otherwise an observer could burn a resume token.
            // The claim is made here, before the read ends, so no other request can take a later copy from this one.
            // One closure per session resume request, not per packet of an established session.
            bool ACCEPT(SessionEntry session) => SessionResumeProof.IsRequestValid(session.Snapshot, sessionToken, proof)
                && (claimed || entry is null || (claimed = entry.TryUse()));
            scope = s_sessionService is SessionService own
                ? await own.ReadForResumeAsync(sessionToken, ACCEPT).ConfigureAwait(false)
                : await s_sessionService.ConsumeAsync(sessionToken, ACCEPT).ConfigureAwait(false);
        }
        catch when (claimed && !used)
        {
            await entry!.RetireAsync(version).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (reading)
            {
                entry!.EndRead();
            }
        }

        // Refused although the token was claimed: nothing stays stored under it. A second read (used) leaves this to
        // the caller, which retires the token whatever the outcome.
        if (!scope.IsValid && claimed && !used)
        {
            await entry!.RetireAsync(version).ConfigureAwait(false);
        }

        return (scope, version, isFinal && reading);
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
