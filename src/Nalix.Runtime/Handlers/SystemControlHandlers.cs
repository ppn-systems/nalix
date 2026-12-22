// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Injection;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Extensions;
using Nalix.Codec.Pooling;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Environment.Memory;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Internal;
using Nalix.Runtime.Internal.Pipelines;
using Nalix.Runtime.Internal.RateLimiting;
using Nalix.Runtime.Sessions;

namespace Nalix.Runtime.Handlers;

/// <summary>
/// Provides handlers for system-level control packets like PING and PONG.
/// </summary>
[PacketHandler("Nalix.Control")]
public static partial class SystemControlHandlers
{
    /// <summary>
    /// Handles incoming system control packets.
    /// </summary>
    /// <param name="context">The packet context.</param>
    /// <returns>A responding control packet or null.</returns>
    [ReservedOpcodePermitted]
    [PacketEncryption(false)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(ProtocolOpCode.SYSTEM_CONTROL)]
    public static ValueTask HandleAsync(IPacketContext<Control> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Control packet = context.Packet;
        switch (packet.Type)
        {
            case ControlType.DISCONNECT:
                HandleDisconnect(context, packet);
                break;
            case ControlType.PING:
                // Handled by SystemTimeSyncHandlers
                break;
            case ControlType.SESSION_REKEY:
                return HandleSessionRekey(context, packet);
            case ControlType.CIPHER_UPDATE:
                return HandleCipherUpdate(context, packet);
            case ControlType.TIMESYNCREQUEST:
                // Handled by SystemTimeSyncHandlers
                break;
            case ControlType.ERROR:
                HandleError(context, packet);
                break;
            case ControlType.FAIL:
                HandleFail(context.Connection, packet);
                break;
            case ControlType.NOTICE:
                HandleNotice(context.Connection, packet);
                break;
            case ControlType.POW_REQUEST:
                return HandlePowRequest(context);
            case ControlType.PUBLIC_KEY_REQUEST:
                return HandlePublicKeyRequest(context, packet);
            case ControlType.CIPHER_UPDATE_ACK:
                break;
            // Server generally does not need to send back automatic replies for these
            case ControlType.PONG:              // PONG received if Server pings Client
            case ControlType.SESSION_REKEY_ACK: // Client ACK (if Server inititated)
            case ControlType.SHUTDOWN:          // Ignored by default unless admin system handles it

            // These types are not implemented on the server side:
            // 1.Incorrect protocol direction(e.g., TIMESYNCRESPONSE is sent by the server).
            // 2.Processed at a lower layer(Transport/ Session Layer).
            // 3.These are types reserved for the future.
            case ControlType.NONE:
            case ControlType.RESUME:
            case ControlType.REDIRECT:
            case ControlType.TIMEOUT:
            case ControlType.TIMESYNCRESPONSE:
            case ControlType.RESERVED1:
            case ControlType.RESERVED2:
            default:
                break;
        }

        return default;
    }

    #region Fields

    [Inject]
    private static IProofOfWorkPolicy? s_powPolicy;

    [Inject]
    private static ISessionService? s_sessionService;

    private static readonly ConditionalWeakTable<RuntimeConnectionState, PreAuthControlCooldownState> s_cooldowns = new();

    private sealed class PreAuthControlCooldownState
    {
        public long PowRequestLastSentAtMs;
        public long PublicKeyRequestLastSentAtMs;
    }

    #endregion Fields

    #region Private Methods

    /// <summary>
    /// Handles the incoming POW_REQUEST control packet.
    /// Note: This method is called directly by SystemControlHandlers, so it does not need a [PacketOpcode] attribute.
    /// </summary>
    private static ValueTask HandlePowRequest(IPacketContext<Control> context)
    {
        if (context.Connection.Transport is IDatagramTransport)
        {
            // Session control runs on the stream connection only, not on datagram sessions.
            return default;
        }

        if (!DirectiveGuard.TryAcquire(
                context.Connection,
                static state => s_cooldowns.GetOrCreateValue(state).PowRequestLastSentAtMs,
                static (state, val) => s_cooldowns.GetOrCreateValue(state).PowRequestLastSentAtMs = val))
        {
            return default;
        }

        byte diff = GetRequiredPowDifficulty();

        long ts = System.Environment.TickCount64; // Using ticks as simple timestamp
        (Bytes32 nonce, Bytes32 mac) = ProofOfWork.CreateChallenge(diff, context.Connection.ConnectionId, ts);

        PacketScope<ProofOfWorkChallenge> lease = PacketFactory<ProofOfWorkChallenge>.Acquire();
        try
        {
            ProofOfWorkChallenge challenge = lease.Value;
            challenge.Initialize(nonce, diff, ts, mac);
            challenge.SequenceId = context.Packet.SequenceId;

            return context.Sender.SendAsync(challenge).DisposeOnCompletionAsync(lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets the Proof-of-Work difficulty the server currently requires: the difficulty a new challenge is
    /// issued at, and the minimum difficulty an answered challenge must carry to be accepted.
    /// </summary>
    internal static byte GetRequiredPowDifficulty()
    {
        IProofOfWorkPolicy? policy = s_powPolicy;
        if (policy is null)
        {
            return 12; // Fallback
        }

        // The policy may report 0 (AdaptivePowMinDifficulty = 0 under normal load), but the proof handler
        // rejects difficulty 0, so a client answering this challenge would be disconnected. Require at least 1.
        return Math.Max((byte)1, policy.CurrentDifficulty);
    }

    private static ValueTask HandleCipherUpdate(IPacketContext<Control> context, Control packet)
    {
        if (context.Connection.Transport is IDatagramTransport)
        {
            return default;
        }

        IConnection connection = context.Connection;
        if (!connection.GetRuntimeState().HandshakeEstablished || !context.EncryptedOnWire)
        {
            connection.Disconnect("CIPHER_UPDATE requires an established, encrypted session.");
            return default;
        }

        CipherSuiteType requestedCipher = (CipherSuiteType)packet.Reason;
        // Only authenticated (AEAD) suites may be negotiated: the plain stream ciphers carry no integrity
        // protection and the AEAD envelope engine rejects them, so accepting one would only weaken or break the session.
        if ((ushort)packet.Reason > byte.MaxValue ||
            requestedCipher is not (CipherSuiteType.Chacha20Poly1305 or CipherSuiteType.Salsa20Poly1305))
        {
            connection.Disconnect("Invalid or disallowed cipher suite requested.");
            return default;
        }

        return SAVE_SESSION_AFTER(
            connection,
            MUTATE_AND_SEND_ACK(
                connection,
                packet,
                context.CancellationToken,
                ControlType.CIPHER_UPDATE_ACK,
                requestedCipher,
                isRekey: false));
    }

    private static ValueTask HandleSessionRekey(IPacketContext<Control> context, Control packet)
    {
        if (context.Connection.Transport is IDatagramTransport)
        {
            // Session control runs on the stream connection only, not on datagram sessions.
            return default;
        }

        IConnection connection = context.Connection;

        if (!connection.GetRuntimeState().HandshakeEstablished || !context.EncryptedOnWire)
        {
            connection.Disconnect("Cannot perform Rekey before Handshake is established.");
            return default;
        }

        return SAVE_SESSION_AFTER(
            connection,
            MUTATE_AND_SEND_ACK(
                connection,
                packet,
                context.CancellationToken,
                ControlType.SESSION_REKEY_ACK,
                requestedCipher: default,
                isRekey: true));
    }

    /// <summary>
    /// Saves the session again once a rekey or cipher update was acknowledged. The stored snapshot still holds the
    /// key and suite from its last save (the handshake), and a resume while this connection is still open is checked
    /// against that snapshot: without the new save it would reject the client's proof made with the new key, or
    /// restore the old cipher suite.
    /// </summary>
    private static ValueTask SAVE_SESSION_AFTER(IConnection connection, ValueTask ack)
    {
        ISessionService? sessionService = s_sessionService;
        if (sessionService is null)
        {
            return ack;
        }

        if (ack.IsCompletedSuccessfully)
        {
#pragma warning disable CA1849 // The acknowledgement already completed; this only observes it.
            ack.GetAwaiter().GetResult();
#pragma warning restore CA1849
            return SessionSaving.SaveIgnoringFailureAsync(sessionService, connection, "RT.SystemControlHandlers:SaveSession");
        }

        return AWAIT_ACK_AND_SAVE_ASYNC(ack, sessionService, connection);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        static async ValueTask AWAIT_ACK_AND_SAVE_ASYNC(ValueTask ack, ISessionService sessionService, IConnection connection)
        {
            await ack.ConfigureAwait(false);
            await SessionSaving.SaveIgnoringFailureAsync(sessionService, connection, "RT.SystemControlHandlers:SaveSession").ConfigureAwait(false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValueTask MUTATE_AND_SEND_ACK(
        IConnection connection,
        Control packet,
        CancellationToken ct,
        ControlType ackType,
        CipherSuiteType requestedCipher,
        bool isRekey)
    {
        ValueTask<IAsyncDisposable> lockVt = connection.Transport.AcquireSendLockAsync(ct);
        if (lockVt.IsCompletedSuccessfully)
        {
            return EXECUTE_WITH_LOCK(connection, packet, ct, lockVt.Result, ackType, requestedCipher, isRekey);
        }

        return AWAIT_LOCK_AND_EXECUTE_ASYNC(lockVt, connection, packet, ct, ackType, requestedCipher, isRekey);
    }

    private static ValueTask EXECUTE_WITH_LOCK(
        IConnection connection,
        Control packet,
        CancellationToken ct,
        IAsyncDisposable sendLock,
        ControlType ackType,
        CipherSuiteType requestedCipher,
        bool isRekey)
    {
        try
        {
            if (isRekey)
            {
                // Apply the new secret using HKDF Ratcheting
                connection.Secret = HandshakeX25519.DeriveRekeySecret(connection.Secret);

                // Reset the sequence counters to prevent overflow
                connection.Transport.SendSequence.Reset();
                connection.Transport.ReceiveSequence.Reset();
            }
            else
            {
                connection.Algorithm = requestedCipher;
            }

            BufferLease rawLease;
            using (PacketScope<Control> lease = PacketFactory<Control>.Acquire())
            {
                Control ack = lease.Value;
                ack.Initialize(ackType, packet.SequenceId, packet.Flags, ProtocolReason.NONE);
                rawLease = PacketPipeline.Serialize(ack, zeroOnDispose: false);
            }

            ValueTask sendVt;
            try
            {
                sendVt = connection.Transport.SendAsyncCore(rawLease.Memory, ct);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                rawLease.Dispose();
                throw;
            }

            if (sendVt.IsCompletedSuccessfully)
            {
                rawLease.Dispose();

                ValueTask disposeVt = sendLock.DisposeAsync();
                return disposeVt.IsCompletedSuccessfully ? default : AWAIT_DISPOSE_ASYNC(disposeVt);
            }

            return AWAIT_SEND_AND_CLEANUP_ASYNC(sendVt, rawLease, sendLock);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            ValueTask disposeVt = sendLock.DisposeAsync();
            if (disposeVt.IsCompletedSuccessfully)
            {
                throw;
            }

            return AWAIT_DISPOSE_AND_RETHROW_ASYNC(disposeVt, ExceptionDispatchInfo.Capture(ex));
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        static async ValueTask AWAIT_DISPOSE_ASYNC(ValueTask disposeVt)
            => await disposeVt.ConfigureAwait(false);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        static async ValueTask AWAIT_DISPOSE_AND_RETHROW_ASYNC(ValueTask disposeVt, ExceptionDispatchInfo edi)
        {
            await disposeVt.ConfigureAwait(false);
            edi.Throw();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AWAIT_LOCK_AND_EXECUTE_ASYNC(
        ValueTask<IAsyncDisposable> lockVt,
        IConnection connection,
        Control packet,
        CancellationToken ct,
        ControlType ackType,
        CipherSuiteType requestedCipher,
        bool isRekey)
    {
        IAsyncDisposable sendLock = await lockVt.ConfigureAwait(false);
        await EXECUTE_WITH_LOCK(connection, packet, ct, sendLock, ackType, requestedCipher, isRekey).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AWAIT_SEND_AND_CLEANUP_ASYNC(
        ValueTask sendVt,
        BufferLease rawLease,
        IAsyncDisposable sendLock)
    {
        try
        {
            await sendVt.ConfigureAwait(false);
        }
        finally
        {
            rawLease.Dispose();
            await sendLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "<Pending>")]
    [SuppressMessage("Style", "IDE0022:Use expression body for method", Justification = "<Pending>")]
    private static void HandleDisconnect(IPacketContext<Control> context, Control packet)
    {
        context.Connection.Disconnect("Client requested disconnect via Control frame.");
    }

    private static void HandleError(IPacketContext<Control> context, Control packet)
    {
        IConnection connection = context.Connection;

        connection.Disconnect($"Client reported ERROR: {packet.Reason}");

        if (connection.Level < PermissionLevel.USER)
        {
            return;
        }

        if (!DirectiveGuard.TryAcquire(connection,
            state => state.InboundControlLogLastSentAtMs,
            (state, val) => state.InboundControlLogLastSentAtMs = val))
        {
            return;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Information))
        {
            DiagnosticsEvents.Write(
                DiagnosticsEvents.Internal.Information,
                new DiagnosticLog("RT.SystemControlHandlers:HandleAsync", $"error ep={connection.NetworkEndpoint} reason={packet.Reason}"));
        }
    }

    private static void HandleFail(IConnection connection, Control packet)
    {
        connection.Disconnect($"Client reported FAIL: {packet.Reason}");

        if (connection.Level < PermissionLevel.USER)
        {
            return;
        }

        if (!DirectiveGuard.TryAcquire(connection,
            state => state.InboundControlLogLastSentAtMs,
            (state, val) => state.InboundControlLogLastSentAtMs = val))
        {
            return;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
        {
            DiagnosticsEvents.Write(
                DiagnosticsEvents.Internal.Warning,
                new DiagnosticLog("RT.SystemControlHandlers:HandleAsync", $"fail ep={connection.NetworkEndpoint} reason={packet.Reason}"));
        }
    }

    private static void HandleNotice(IConnection connection, Control packet)
    {
        if (connection.Level < PermissionLevel.USER)
        {
            return;
        }

        if (!DirectiveGuard.TryAcquire(connection,
            state => state.InboundControlLogLastSentAtMs,
            (state, val) => state.InboundControlLogLastSentAtMs = val))
        {
            return;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
        {
            DiagnosticsEvents.Write(
                DiagnosticsEvents.Internal.Debug,
                new DiagnosticLog("RT.SystemControlHandlers:HandleAsync", $"notice ep={connection.NetworkEndpoint} reason={packet.Reason}"));
        }
    }

    private static ValueTask HandlePublicKeyRequest(IPacketContext<Control> context, Control packet)
    {
        if (context.Connection.Transport is IDatagramTransport)
        {
            // Session control runs on the stream connection only, not on datagram sessions.
            return default;
        }

        // Key exchange must happen BEFORE handshake.
        if (context.Connection.GetRuntimeState().HandshakeEstablished)
        {
            context.Connection.Disconnect("Key exchange requested after handshake was established (State Violation).");
            return default;
        }

        if (!DirectiveGuard.TryAcquire(
                context.Connection,
                static state => s_cooldowns.GetOrCreateValue(state).PublicKeyRequestLastSentAtMs,
                static (state, val) => s_cooldowns.GetOrCreateValue(state).PublicKeyRequestLastSentAtMs = val))
        {
            return default;
        }

        PacketScope<SessionTofu> lease = PacketFactory<SessionTofu>.Acquire();
        try
        {
            SessionTofu reply = lease.Value;
            reply.Initialize(HandshakeHandlers.ServerPublicKey);

            // Preserve reliability flag from the request
            reply.SequenceId = packet.SequenceId;

            return context.Sender.SendAsync(reply).DisposeOnCompletionAsync(lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    #endregion Private Methods
}
