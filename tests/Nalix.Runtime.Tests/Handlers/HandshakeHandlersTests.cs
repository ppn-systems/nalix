// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Environment.Sequencing;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Handlers;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.ProcessWideServices)]
public sealed class HandshakeHandlersTests
{
    [Fact]
    public async Task HandleSessionProofAsync_WhenProofIsValid_RestartsBothSequenceCounters()
    {
        System.Type hsContextType = typeof(HandshakeHandlers).GetNestedType("HandshakeContext", BindingFlags.NonPublic)!;
        object state = typeof(ObjectPoolManager)
            .GetMethod(nameof(ObjectPoolManager.Get), BindingFlags.Public | BindingFlags.Instance)!
            .MakeGenericMethod(hsContextType)
            .Invoke(ObjectPoolManager.Shared, null)!;

        Bytes32 sharedSecret = new([.. System.Linq.Enumerable.Repeat((byte)0x11, 32)]);
        Bytes32 transcriptHash = new([.. System.Linq.Enumerable.Repeat((byte)0x22, 32)]);
        hsContextType.GetField("SharedSecret")!.SetValue(state, sharedSecret);
        hsContextType.GetField("TranscriptHash")!.SetValue(state, transcriptHash);
        hsContextType.GetField("SessionKey")!.SetValue(state, new Bytes32([.. System.Linq.Enumerable.Repeat((byte)0x33, 32)]));

        // Progress made before the key: the client restarts both directions at 0 for the new session.
        SequenceCounter send = new(40);
        SequenceCounter receive = new(50);
        using FakeConnection connection = new(new FakeTransport(send, receive));
        ConnectionRuntimeStateAccessor.SetHandshakeState(connection, state);

        SessionProof proof = new();
        proof.Initialize(HandshakeX25519.ComputeClientProof(sharedSecret, transcriptHash));

        using (PacketContext<SessionProof> context = PacketContextFactory.Create(proof, connection, encryptedOnWire: false))
        {
            await HandshakeHandlers.HandleSessionProofAsync(context);
        }

        connection.Secret.IsZero.Should().BeFalse("a valid proof installs the session key");
        receive.Current().Should().Be(0, "the session's first encrypted frame must not be rejected as a replay");
        send.Current().Should().BeLessThanOrEqualTo(1, "the server's sends restart with the new key");
    }

    [Fact]
    public async Task HandleSessionProofAsync_AfterProofOfWorkShortenedIdleTimeout_RestoresConfiguredIdleTimeout()
    {
        using FakeConnection connection = new();

        // What HandleSessionInitAsync does to a connection while the server is under attack.
        connection.UpdateIdleTimeout(5000);
        connection.Attributes[ConnectionAttributes.HandshakeDeadlineExtension] = 5000;

        await CompleteHandshakeAsync(connection);

        connection.Level.Should().Be(PermissionLevel.ESTABLISHED);
        connection.IdleTimeoutMs.Should().Be(FakeConnection.ConfiguredIdleTimeoutMs, "the shortened timeout only covers the proof-of-work stage");
    }

    [Fact]
    public async Task HandleSessionProofAsync_WithoutProofOfWorkStage_KeepsIdleTimeout()
    {
        using FakeConnection connection = new();
        connection.UpdateIdleTimeout(90_000);

        await CompleteHandshakeAsync(connection);

        connection.Level.Should().Be(PermissionLevel.ESTABLISHED);
        connection.IdleTimeoutMs.Should().Be(90_000);
    }

    [Fact]
    public async Task HandleSessionProofAsync_WhenSessionStoreFails_StillSendsSessionEstablished()
    {
        FieldInfo field = typeof(HandshakeHandlers).GetField("s_sessionService", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? previous = field.GetValue(null);
        ISessionService failing = Substitute.For<ISessionService>();
        _ = failing.SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new IOException("store down")));
        field.SetValue(null, failing);
        try
        {
            using FakeConnection connection = new();

            // The handshake is committed before the save; a store failure used to escape and withhold the reply,
            // leaving the client with a failed handshake the server already considered done.
            await CompleteHandshakeAsync(connection);

            connection.Level.Should().Be(PermissionLevel.ESTABLISHED);
            connection.FakeTcp.SentMessages.Should().HaveCount(1, "SESSION_ESTABLISHED is still sent");
        }
        finally
        {
            field.SetValue(null, previous);
        }
    }

    private static async Task CompleteHandshakeAsync(FakeConnection connection)
    {
        System.Type hsContextType = typeof(HandshakeHandlers).GetNestedType("HandshakeContext", BindingFlags.NonPublic)!;
        object state = typeof(ObjectPoolManager)
            .GetMethod(nameof(ObjectPoolManager.Get), BindingFlags.Public | BindingFlags.Instance)!
            .MakeGenericMethod(hsContextType)
            .Invoke(ObjectPoolManager.Shared, null)!;

        Bytes32 sharedSecret = new([.. System.Linq.Enumerable.Repeat((byte)0x11, 32)]);
        Bytes32 transcriptHash = new([.. System.Linq.Enumerable.Repeat((byte)0x22, 32)]);
        hsContextType.GetField("SharedSecret")!.SetValue(state, sharedSecret);
        hsContextType.GetField("TranscriptHash")!.SetValue(state, transcriptHash);
        hsContextType.GetField("SessionKey")!.SetValue(state, new Bytes32([.. System.Linq.Enumerable.Repeat((byte)0x33, 32)]));
        ConnectionRuntimeStateAccessor.SetHandshakeState(connection, state);

        SessionProof proof = new();
        proof.Initialize(HandshakeX25519.ComputeClientProof(sharedSecret, transcriptHash));

        using PacketContext<SessionProof> context = PacketContextFactory.Create(proof, connection, encryptedOnWire: false);
        await HandshakeHandlers.HandleSessionProofAsync(context);
    }

    [Fact]
    public async Task HandleSessionProofAsync_WhenProofFailsConcurrently_DoesNotDoubleReturnHandshakeContextToPool()
    {
        System.Type? hsContextType = typeof(HandshakeHandlers).GetNestedType("HandshakeContext", BindingFlags.NonPublic);
        hsContextType.Should().NotBeNull();

        MethodInfo getMethod = typeof(ObjectPoolManager)
            .GetMethod(nameof(ObjectPoolManager.Get), BindingFlags.Public | BindingFlags.Instance)!
            .MakeGenericMethod(hsContextType!);

        object pooledContext = getMethod.Invoke(ObjectPoolManager.Shared, null)!;

        using FakeConnection connection = new();
        ConnectionRuntimeStateAccessor.SetHandshakeState(connection, pooledContext);

        MethodInfo rejectMethod = typeof(HandshakeHandlers).GetMethod(
            "RejectHandshakeAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        SessionProof proofPacket = new();
        proofPacket.Initialize(Bytes32.Zero);

        using (PacketContext<SessionProof> ctx1 = PacketContextFactory.Create(proofPacket, connection, encryptedOnWire: false))
        using (PacketContext<SessionProof> ctx2 = PacketContextFactory.Create(proofPacket, connection, encryptedOnWire: false))
        {
            // Simulate HandleSessionProofAsync + RejectHandshakeAsync racing on the same connection's HandshakeState
            ValueTask vt1 = HandshakeHandlers.HandleSessionProofAsync(ctx1);
            ValueTask vt2 = (ValueTask)rejectMethod.Invoke(null, [connection, ctx2.Sender, ProtocolReason.SIGNATURE_INVALID])!;
            await vt1;
            await vt2;
        }

        // Rent two instances from the pool: if the failed proof returned `pooledContext` twice,
        // or if HandleSessionProofAsync leaked / double-returned `pooledContext`, check pool integrity:
        // Note: In unpatched HandleSessionProofAsync, when packet.Proof != expectedProof (line 230),
        // TryGetState did NOT clear HandshakeState unless RejectHandshakeAsync cleared it non-atomically!
        // Let's also test the exact non-atomic race by invoking TryGetState + RejectHandshakeAsync:
        object rent1 = getMethod.Invoke(ObjectPoolManager.Shared, null)!;
        object rent2 = getMethod.Invoke(ObjectPoolManager.Shared, null)!;

        try
        {
            MethodInfo tryGetStateMethod = typeof(HandshakeHandlers).GetMethod(
                "TryGetState",
                BindingFlags.Static | BindingFlags.NonPublic)!;

            ConnectionRuntimeStateAccessor.SetHandshakeState(connection, rent1);
            object?[] argsA = [connection, null];
            object?[] argsB = [connection, null];

            bool gotA = (bool)tryGetStateMethod.Invoke(null, argsA)!;
            bool gotB = (bool)tryGetStateMethod.Invoke(null, argsB)!;

            (gotA && gotB).Should().BeFalse("TryGetState must atomically consume HandshakeState via Interlocked.Exchange so two callers can never obtain the same pooled HandshakeContext");
        }
        finally
        {
            MethodInfo returnMethod = typeof(ObjectPoolManager)
                .GetMethod(nameof(ObjectPoolManager.Return), BindingFlags.Public | BindingFlags.Instance)!
                .MakeGenericMethod(hsContextType!);
            returnMethod.Invoke(ObjectPoolManager.Shared, [rent1]);
            if (!ReferenceEquals(rent1, rent2))
            {
                returnMethod.Invoke(ObjectPoolManager.Shared, [rent2]);
            }
        }
    }

    [Fact]
    public async Task HandleSessionInitAsync_WhenClientDisconnectsBeforeProof_ReclaimsHandshakeContextAndZeroesSecrets()
    {
        string certPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nalix-hs-{System.Guid.NewGuid():N}.private");
        System.IO.File.WriteAllText(certPath, "0000000000000000000000000000000000000000000000000000000000000001");
        try
        {
            HandshakeHandlers.SetCertificatePath(certPath);

            using FakeConnection connection = new();
            byte[] clientKey = new byte[32];
            clientKey[0] = 0x2A;
            clientKey[31] = 0x42;
            Nalix.Codec.Security.Asymmetric.X25519.X25519KeyPair pair = Nalix.Codec.Security.Asymmetric.X25519.GenerateKeyPair();
            try
            {
                SessionInit init = new();
                init.Initialize(pair.PublicKey, new Bytes32(clientKey));

                using PacketContext<SessionInit> ctx = PacketContextFactory.Create(init, connection, encryptedOnWire: false);
                await HandshakeHandlers.HandleSessionInitAsync(ctx);
            }
            finally
            {
                pair.Wipe();
            }

            object? published = ConnectionRuntimeStateAccessor.GetHandshakeState(connection);
            published.Should().NotBeNull();

            // Simulate client dropping connection mid-handshake without sending SESSION_PROOF.
            connection.RaiseConnectionClosed();

            ConnectionRuntimeStateAccessor.GetHandshakeState(connection).Should().BeNull();
            System.Type hsType = published!.GetType();
            Bytes32 sessionKey = (Bytes32) hsType.GetField("SessionKey")!.GetValue(published)!;
            Bytes32 sharedSecret = (Bytes32) hsType.GetField("SharedSecret")!.GetValue(published)!;
            Bytes32 transcript = (Bytes32) hsType.GetField("TranscriptHash")!.GetValue(published)!;
            Assert.True(sessionKey.IsZero);
            Assert.True(sharedSecret.IsZero);
            Assert.True(transcript.IsZero);
        }
        finally
        {
            System.IO.File.Delete(certPath);
        }
    }

    /// <summary>
    /// A connection that dies around the challenge may raise no close event the handler can see: the event already fired
    /// before it subscribed, or the send just fails. The context must go back to the pool anyway.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleSessionInitAsync_WhenConnectionDiesWithoutCloseEvent_ReturnsHandshakeContext(bool sendFails)
    {
        string certPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nalix-hs-{System.Guid.NewGuid():N}.private");
        System.IO.File.WriteAllText(certPath, "0000000000000000000000000000000000000000000000000000000000000001");
        try
        {
            HandshakeHandlers.SetCertificatePath(certPath);

            using FakeConnection connection = new();
            object? published = null;
            connection.FakeTcp.BeforeSend = async () =>
            {
                published = ConnectionRuntimeStateAccessor.GetHandshakeState(connection);
                await Task.Yield();
                if (sendFails)
                {
                    throw new System.IO.IOException("connection reset");
                }

                connection.Dispose();
            };

            Nalix.Codec.Security.Asymmetric.X25519.X25519KeyPair pair = Nalix.Codec.Security.Asymmetric.X25519.GenerateKeyPair();
            SessionInit init = new();
            init.Initialize(pair.PublicKey, pair.PublicKey);
            pair.Wipe();

            using PacketContext<SessionInit> ctx = PacketContextFactory.Create(init, connection, encryptedOnWire: false);
            System.Exception? failure = await Record.ExceptionAsync(async () => await HandshakeHandlers.HandleSessionInitAsync(ctx));

            (failure is not null).Should().Be(sendFails);
            published.Should().NotBeNull();

            // Returning the context to the pool wipes it.
            Bytes32 sessionKey = (Bytes32)published!.GetType().GetField("SessionKey")!.GetValue(published)!;
            sessionKey.IsZero.Should().BeTrue("the context must be wiped and returned to the pool");
        }
        finally
        {
            System.IO.File.Delete(certPath);
        }
    }

    [Fact]
    public async Task SetCertificatePath_ConcurrentWithServerPublicKeyReads_NeverObservesTornIdentity()
    {
        string pathA = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nalix-hsA-{System.Guid.NewGuid():N}.private");
        string pathB = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nalix-hsB-{System.Guid.NewGuid():N}.private");
        System.IO.File.WriteAllText(pathA, new string('1', 64));
        System.IO.File.WriteAllText(pathB, new string('2', 64));

        try
        {
            HandshakeHandlers.SetCertificatePath(pathA);
            Bytes32 pubA = HandshakeHandlers.ServerPublicKey;
            HandshakeHandlers.SetCertificatePath(pathB);
            Bytes32 pubB = HandshakeHandlers.ServerPublicKey;
            Assert.NotEqual(pubA, pubB);

            using System.Threading.CancellationTokenSource cts = new(System.TimeSpan.FromMilliseconds(350));
            System.Exception? mismatch = null;

            Task writer = Task.Run(() =>
            {
                bool flip = false;
                while (!cts.IsCancellationRequested)
                {
                    HandshakeHandlers.SetCertificatePath(flip ? pathA : pathB);
                    flip = !flip;
                }
            });

            Task reader = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    Bytes32 observed = HandshakeHandlers.ServerPublicKey;
                    if (observed != pubA && observed != pubB)
                    {
                        mismatch = new System.InvalidOperationException($"Observed torn public key: {observed}");
                        break;
                    }
                }
            });

            await Task.WhenAll(writer, reader);
            Assert.Null(mismatch);
        }
        finally
        {
            System.IO.File.Delete(pathA);
            System.IO.File.Delete(pathB);
        }
    }
}
