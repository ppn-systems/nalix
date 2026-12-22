// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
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
using Nalix.Codec.Security.Asymmetric;
using Nalix.Codec.Security.Primitives;
using Nalix.Environment.IO;
using Nalix.Environment.Random;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Internal;
using Nalix.Runtime.Security;
using Nalix.Runtime.Sessions;

namespace Nalix.Runtime.Handlers;

/// <summary>
/// Provides handlers for the default server-side X25519 handshake protocol.
/// </summary>
[PacketHandler("Nalix.Handshake")]
public static partial class HandshakeHandlers
{
    #region APIs

    /// <inheritdoc/>
    [ReservedOpcodePermitted]
    [PacketEncryption(false)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(ProtocolOpCode.SESSION_INIT)]
    public static ValueTask HandleSessionInitAsync(IPacketContext<SessionInit> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Connection.Transport is IDatagramTransport)
        {
            // Session control runs on the stream connection only, not on datagram sessions.
            return default;
        }

        SessionInit packet = context.Packet;
        IConnection connection = context.Connection;

        if (connection.GetRuntimeState().HandshakeEstablished)
        {
            return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.STATE_VIOLATION);
        }

        if (s_powPolicy != null && s_powPolicy.IsUnderAttack)
        {
            if (connection.Level < PermissionLevel.POW_VERIFIED)
            {
                // Adaptive Timeout: Expected solve time + 5 seconds network buffer, clamped to [5s, 60s]
                // to prevent 32-bit signed left-shift overflow when CurrentDifficulty >= 31.
                int shift = Math.Clamp((int)s_powPolicy.CurrentDifficulty, 0, 24);
                int adaptiveTimeoutMs = (int)Math.Min(60_000L, ((1L << shift) / 500L) + 5000L);

                PacketScope<Control> error = PacketFactory<Control>.Acquire();
                try
                {
                    error.Value.Initialize(ControlType.ERROR, reasonCode: ProtocolReason.POW_REQUIRED, flags: PacketFlags.SYSTEM);
                    connection.UpdateIdleTimeout(adaptiveTimeoutMs);
                    if (!connection.Attributes.ContainsKey(ConnectionAttributes.HandshakeDeadlineExtension))
                    {
                        connection.Attributes[ConnectionAttributes.HandshakeDeadlineExtension] = adaptiveTimeoutMs;
                    }
                    return context.Sender.SendAsync(error.Value).DisposeOnCompletionAsync(error);
                }
                catch
                {
                    error.Dispose();
                    throw;
                }
            }
        }

        // Kept for the whole handler: once the connection is disposed its attributes can no longer be read, and the
        // context published below must still be found and returned.
        RuntimeConnectionState runtimeState = connection.GetRuntimeState();

        if (!TryAcquireHandshakeSlot(runtimeState))
        {
            return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.STATE_VIOLATION);
        }

        // Subscribed before the key agreement, not after: a client that drops during it then releases the slot, and
        // publishing below fails instead of storing a context that no close event will ever reclaim.
        connection.ConnectionClosed += s_onConnectionClosed;

        X25519.X25519KeyPair serverKey = X25519.GenerateKeyPair();

        // Declared up front so the finally below scrubs them on every exit path — including the
        // early rejects. Each is a value type, so a copy of the key material would otherwise stay
        // readable in this frame after the handshake completes.
        Bytes32 sharedSecretEE = default;
        Bytes32 sharedSecretSE = default;
        Bytes32 masterSecret = default;

        try
        {
            try
            {
                sharedSecretEE = X25519.Agreement(serverKey.PrivateKey, packet.PublicKey);
            }
            catch (InvalidOperationException)
            {
                return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.DECRYPTION_FAILED);
            }

            if (sharedSecretEE.IsZero)
            {
                return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.DECRYPTION_FAILED);
            }

            try
            {
                sharedSecretSE = X25519.Agreement(Volatile.Read(ref s_identity).Certificate, packet.PublicKey);
            }
            catch (InvalidOperationException)
            {
                return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.DECRYPTION_FAILED);
            }

            if (sharedSecretSE.IsZero)
            {
                return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.DECRYPTION_FAILED);
            }

            masterSecret = HandshakeX25519.ComputeMasterSecret(sharedSecretEE, sharedSecretSE);

            Span<byte> nonceBytes = stackalloc byte[Bytes32.Size];
            Csprng.Fill(nonceBytes);
            Bytes32 serverNonce = new(nonceBytes);
            MemorySecurity.ZeroMemory(nonceBytes);

            Bytes32 transcriptHash = HandshakeX25519.ComputeTranscriptHash(
                packet.PublicKey,
                packet.Nonce,
                serverKey.PublicKey,
                serverNonce);

            HandshakeContext state = s_pool.Get<HandshakeContext>();
            state.SharedSecret = masterSecret;
            state.TranscriptHash = transcriptHash;
            state.SessionKey = HandshakeX25519.DeriveSessionKey(masterSecret, packet.Nonce, serverNonce, transcriptHash);

            if (!TryPublishHandshakeState(runtimeState, state))
            {
                s_pool.Return(state);
                return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.STATE_VIOLATION);
            }

            PacketScope<SessionChallenge> lease = PacketFactory<SessionChallenge>.Acquire();
            try
            {
                SessionChallenge reply = lease.Value;

                reply.Initialize(serverKey.PublicKey, serverNonce, HandshakeX25519.ComputeServerProof(masterSecret, transcriptHash));
                reply.SequenceId = packet.SequenceId;

                return AwaitChallengeAsync(context.Sender.SendAsync(reply).DisposeOnCompletionAsync(lease), connection, runtimeState);
            }
            catch
            {
                ReclaimHandshakeState(connection, runtimeState);
                lease.Dispose();
                throw;
            }
        }
        finally
        {
            serverKey.Wipe();
            Bytes32.Wipe(ref sharedSecretEE);
            Bytes32.Wipe(ref sharedSecretSE);
            Bytes32.Wipe(ref masterSecret);
        }

        // A client that never got the challenge cannot answer it, and a connection that was already closing when the
        // handler subscribed raises no further close event: in both cases nothing else would return the context.
        static async ValueTask AwaitChallengeAsync(ValueTask pending, IConnection connection, RuntimeConnectionState runtimeState)
        {
            bool sent = false;
            try
            {
                await pending.ConfigureAwait(false);
                sent = true;
            }
            finally
            {
                if (!sent || connection.IsDisposed)
                {
                    ReclaimHandshakeState(connection, runtimeState);
                }
            }
        }
    }

    /// <inheritdoc/>
    [ReservedOpcodePermitted]
    [PacketEncryption(false)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode((ushort)ProtocolOpCode.SESSION_PROOF)]
    public static ValueTask HandleSessionProofAsync(IPacketContext<SessionProof> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Connection.Transport is IDatagramTransport)
        {
            // Session control runs on the stream connection only, not on datagram sessions.
            return default;
        }

        SessionProof packet = context.Packet;
        IConnection connection = context.Connection;

        if (connection.GetRuntimeState().HandshakeEstablished)
        {
            return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.STATE_VIOLATION);
        }

        if (s_powPolicy != null && s_powPolicy.IsUnderAttack)
        {
            if (connection.Level < PermissionLevel.POW_VERIFIED)
            {
                PacketScope<Control> error = PacketFactory<Control>.Acquire();
                try
                {
                    error.Value.Initialize(ControlType.ERROR, reasonCode: ProtocolReason.POW_REQUIRED, flags: PacketFlags.SYSTEM);
                    return context.Sender.SendAsync(error.Value).DisposeOnCompletionAsync(error);
                }
                catch
                {
                    error.Dispose();
                    throw;
                }
            }
        }

        if (!TryGetState(connection, out HandshakeContext? state) || state is null)
        {
            return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.STATE_VIOLATION);
        }

        Bytes32 expectedFinish;
        try
        {
            Bytes32 expectedProof = HandshakeX25519.ComputeClientProof(state.SharedSecret, state.TranscriptHash);
            if (packet.Proof != expectedProof)
            {
                return RejectHandshakeAsync(connection, context.Sender, ProtocolReason.SIGNATURE_INVALID);
            }

            connection.Secret = state.SessionKey;
            connection.Algorithm = CipherSuiteType.Chacha20Poly1305;

            // A new key starts a new session: both directions restart at 0, as the client's do (and as on rekey).
            // Without this, receive progress made before the key would reject the session's first frames as replays.
            connection.Transport.SendSequence.Reset();
            connection.Transport.ReceiveSequence.Reset();

            expectedFinish = HandshakeX25519.ComputeServerFinishProof(state.SharedSecret, state.TranscriptHash);
        }
        finally
        {
            s_pool.Return(state);
        }

        if (context.Connection.Level < PermissionLevel.ESTABLISHED)
        {
            connection.Level = PermissionLevel.ESTABLISHED;
        }

        RuntimeConnectionState runtimeState = connection.GetRuntimeState();

        runtimeState.HandshakeEstablished = true;
        connection.RestoreIdleTimeoutAfterHandshake();

        if (s_sessionService != null)
        {
            return AwaitSaveSessionAndSendAsync(context, expectedFinish, connection, packet.SequenceId);
        }

        return SendSessionEstablishedAsync(context, expectedFinish, connection, packet.SequenceId);

        static async ValueTask AwaitSaveSessionAndSendAsync(IPacketContext<SessionProof> context, Bytes32 expectedFinish, IConnection connection, ushort sequenceId)
        {
            if (s_sessionService != null)
            {
                // The handshake is already committed above; a store failure must not withhold SESSION_ESTABLISHED.
                await SessionSaving.SaveIgnoringFailureAsync(s_sessionService, connection, "RT.HandshakeHandlers:SessionProof").ConfigureAwait(false);
            }

            await SendSessionEstablishedAsync(context, expectedFinish, connection, sequenceId).ConfigureAwait(false);
        }

        static ValueTask SendSessionEstablishedAsync(IPacketContext<SessionProof> context, Bytes32 expectedFinish, IConnection connection, ushort sequenceId)
        {
            PacketScope<SessionEstablished> lease = PacketFactory<SessionEstablished>.Acquire();
            try
            {
                SessionEstablished reply = lease.Value;

                reply.Initialize(expectedFinish, connection.ConnectionId);
                reply.SequenceId = sequenceId;

                return context.Sender.SendAsync(reply).DisposeOnCompletionAsync(lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Initializes the handshake handlers with the default certificate.
    /// </summary>
    /// <remarks>
    /// This is called automatically by the host builder if no custom certificate path is specified.
    /// </remarks>
    public static void Initialize()
    {
        if (Volatile.Read(ref s_isInitialized) != 0)
        {
            return;
        }

        lock (s_initLock)
        {
            if (Volatile.Read(ref s_isInitialized) != 0)
            {
                return;
            }

            string configDir = Directories.ConfigurationDirectory;
            string certPath = Path.Combine(configDir, "certificate.private");
            if (IS_USING_SHARED_DEFAULT_CONFIG_DIRECTORY(configDir) &&
                DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
            {
                DiagnosticsEvents.Write(
                    DiagnosticsEvents.Internal.Warning,
                    new DiagnosticLog(
                        "RT.HandshakeHandlers:Initialize",
                        $"identity-shared-default-path path={certPath} action=set-UseSecureConnections-path-or-NALIX_APP_NAME-or-NALIX_CONFIG_PATH"));
            }

            LoadCertificate(certPath);
            Volatile.Write(ref s_isInitialized, 1);
        }
    }

    /// <summary>
    /// Sets a custom path for the server identity certificate and initializes it.
    /// </summary>
    /// <param name="path">The absolute path to the certificate file.</param>
    public static void SetCertificatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (s_initLock)
        {
            LoadCertificate(path);
            Volatile.Write(ref s_isInitialized, 1);
        }
    }

    /// <summary>
    /// Configures the internal object pool limits for handshake contexts.
    /// </summary>
    /// <param name="maxCapacity">The maximum number of contexts to retain in the pool.</param>
    /// <param name="preallocCount">The number of contexts to preallocate immediately.</param>
    public static void ConfigureContextPool(int maxCapacity, int preallocCount = 0)
    {
        _ = s_pool.SetMaxCapacity<HandshakeContext>(maxCapacity);

        if (preallocCount > 0)
        {
            _ = s_pool.Prealloc<HandshakeContext>(preallocCount);
        }
    }

    #endregion APIs

    #region Fields

    private sealed class ServerIdentity(Bytes32 certificate, Bytes32 publicKey)
    {
        public Bytes32 Certificate { get; } = certificate;
        public Bytes32 PublicKey { get; } = publicKey;
    }

    private static int s_isInitialized;
    private static readonly Lock s_initLock = new();
    private static ServerIdentity s_identity = new(Bytes32.Zero, Bytes32.Zero);
    private static readonly object s_handshakeClaimToken = new();
    private static readonly EventHandler<IConnectionEventArgs> s_onConnectionClosed = OnConnectionClosed;

    /// <summary>
    /// Gets the server's public key (derived from the certificate).
    /// </summary>
    public static Bytes32 ServerPublicKey => Volatile.Read(ref s_identity).PublicKey;

    [Inject]
    private static ObjectPoolManager s_pool = ObjectPoolManager.Shared;

    [Inject]
    private static ISessionService? s_sessionService;

    [Inject]
    private static IProofOfWorkPolicy? s_powPolicy;

    #endregion Fields

    #region Private Methods

    #region Nested Types

    private sealed class HandshakeContext : IPoolable
    {
        public Bytes32 SessionKey;
        public Bytes32 SharedSecret;
        public Bytes32 TranscriptHash;

        public void ResetForPool()
        {
            MemorySecurity.ZeroMemory(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref SessionKey, 1)));
            MemorySecurity.ZeroMemory(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref SharedSecret, 1)));
            MemorySecurity.ZeroMemory(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref TranscriptHash, 1)));
        }
    }

    #endregion Nested Types

    private static ICertificateStore GetCertificateStore() =>
        InstanceManager.Instance.GetExistingInstance<ICertificateStore>() ??
        InstanceManager.Instance.GetOrCreateInstance<FileCertificateStore>();

    private static void LoadCertificate(string certPath)
    {
        ICertificateStore store = GetCertificateStore();
        try
        {
            Bytes32 cert = store.Load(certPath);
            Bytes32 pub = X25519.GenerateKeyFromPrivateKey(cert).PublicKey;
            Volatile.Write(ref s_identity, new ServerIdentity(cert, pub));
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) && ex is not InternalErrorException)
        {
            throw new InternalErrorException($"Handshake failed: Unable to load server identity from '{certPath}'. Exception detail: " + ex.Message, ex);
        }
    }

    private static ValueTask RejectHandshakeAsync(IConnection connection, IPacketSender sender, ProtocolReason reason)
    {
        ReclaimHandshakeState(connection);

        Control error = new();
        error.Initialize(ControlType.ERROR, reasonCode: reason, flags: PacketFlags.SYSTEM);

        ValueTask pending = sender.SendAsync(error);
        if (pending.IsCompletedSuccessfully)
        {
#pragma warning disable CA1849
            pending.GetAwaiter().GetResult();
#pragma warning restore CA1849
            error.Dispose();
            connection.Disconnect(reason.ToString());
            return default;
        }

        return AwaitRejectAsync(pending, connection, error, reason.ToString());

        static async ValueTask AwaitRejectAsync(ValueTask task, IConnection conn, Control err, string reasonStr)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            finally
            {
                err.Dispose();
                conn.Disconnect(reasonStr);
            }
        }
    }

    private static void OnConnectionClosed(object? sender, IConnectionEventArgs e)
        => ReclaimHandshakeState(e.Connection);

    private static void ReclaimHandshakeState(IConnection connection)
        => ReclaimHandshakeState(connection, connection.GetRuntimeState());

    private static void ReclaimHandshakeState(IConnection connection, RuntimeConnectionState runtimeState)
    {
        connection.ConnectionClosed -= s_onConnectionClosed;
        if (Interlocked.Exchange(ref runtimeState.HandshakeState, null) is HandshakeContext contextState)
        {
            s_pool.Return(contextState);
        }
    }

    private static bool TryGetState(IConnection connection, [NotNullWhen(true)] out HandshakeContext? state)
    {
        connection.ConnectionClosed -= s_onConnectionClosed;
        RuntimeConnectionState runtimeState = connection.GetRuntimeState();

        while (true)
        {
            object? current = Volatile.Read(ref runtimeState.HandshakeState);
            if (current is not HandshakeContext typed)
            {
                state = null;
                return false;
            }

            if (Interlocked.CompareExchange(ref runtimeState.HandshakeState, null, typed) == typed)
            {
                state = typed;
                return true;
            }
        }
    }

    private static bool TryAcquireHandshakeSlot(RuntimeConnectionState runtimeState)
        => Interlocked.CompareExchange(ref runtimeState.HandshakeState, s_handshakeClaimToken, null) == null;

    private static bool TryPublishHandshakeState(RuntimeConnectionState runtimeState, HandshakeContext state)
        => Interlocked.CompareExchange(ref runtimeState.HandshakeState, state, s_handshakeClaimToken) == s_handshakeClaimToken;

    private static bool IS_USING_SHARED_DEFAULT_CONFIG_DIRECTORY(string configDir)
    {
        if (Directories.IsRunningInContainer ||
            !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("NALIX_CONFIG_PATH")) ||
            !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("NALIX_BASE_PATH")) ||
            !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("NALIX_APP_NAME")))
        {
            return false;
        }

        string expectedRoot;
        if (OperatingSystem.IsWindows())
        {
            expectedRoot = Path.Join(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
                "Nalix");
        }
        else
        {
            string? xdg = System.Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            string dataHome = !string.IsNullOrWhiteSpace(xdg)
                ? xdg
                : Path.Join(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".local", "share");
            expectedRoot = Path.Join(dataHome, "Nalix");
        }

        string expectedConfigDir = Path.GetFullPath(Path.Join(expectedRoot, "config"));
        string actualConfigDir = Path.GetFullPath(configDir);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(
            Path.TrimEndingDirectorySeparator(actualConfigDir),
            Path.TrimEndingDirectorySeparator(expectedConfigDir),
            comparison);
    }

    #endregion Private Methods
}
