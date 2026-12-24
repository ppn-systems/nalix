// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Identity;
using Nalix.Framework.Identifiers;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security.Hashing;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;
using Nalix.Environment.Sequencing;
using Nalix.Environment.Time;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Handlers;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.ProcessWideServices)]
public sealed class SessionHandlersResumeTests : IDisposable
{
    private const uint SavedSendSequence = 7;
    private const uint SavedReceiveSequence = 10;
    private const uint TcpWindow = 32;

    private readonly InMemorySessionStore _store = new();
    private readonly SessionService _sessionService;
    private readonly ulong _sessionToken = Snowflake.NewId(SnowflakeType.Session).ToUInt64();

    public SessionHandlersResumeTests()
    {
        _sessionService = new SessionService(store: _store);
        InstanceManager.Instance.Register<ISessionService>(_sessionService);
        SessionHandlers.__InitializeDependencies();
    }

    public void Dispose()
    {
        _ = InstanceManager.Instance.RemoveInstance(typeof(ISessionService));
        _sessionService.Dispose();
    }

    [Fact]
    public async Task HandleAsync_WhenResumed_RejectsFramesReceivedBeforeResume()
    {
        Bytes32 secret = NewSecret(0xA5);
        SequenceCounter receive = new();
        receive.UpdateTo(SavedReceiveSequence);
        FakeConnection connection = new(new FakeTransport(new SequenceCounter(), receive));

        await StoreSessionAsync(secret);
        await ResumeAsync(connection, secret);

        // Frames at or below the last accepted sequence were already processed before the resume.
        for (uint seq = 1; seq <= SavedReceiveSequence; seq++)
        {
            Assert.False(connection.Transport.ReceiveSequence.IsValid(seq, window: TcpWindow), $"seq {seq} must be rejected as replay");
        }

        Assert.True(connection.Transport.ReceiveSequence.IsValid(SavedReceiveSequence + 1, window: TcpWindow));
    }

    [Fact]
    public async Task HandleAsync_WhenResumed_ContinuesSendSequenceFromSnapshot()
    {
        Bytes32 secret = NewSecret(0x5A);
        FakeConnection connection = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));

        await StoreSessionAsync(secret);
        await ResumeAsync(connection, secret);

        // The encrypted resume response takes the first sequence after the snapshot.
        Assert.Equal(SavedSendSequence + 1, connection.Transport.SendSequence.Current());
        Assert.Equal(SavedSendSequence + 2, connection.Transport.SendSequence.Next());
    }

    [Fact]
    public async Task HandleAsync_WhenUserIdSetOnConnection_PreservesUserIdAcrossSessionSnapshotAndResume()
    {
        Bytes32 secret = NewSecret(0x7B);
        FakeConnection original = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()))
        {
            Secret = secret,
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            UserId = "user-42"
        };
        SessionFactory factory = new();
        SessionEntry saved = factory.CreateSession(original);
        await _store.StoreAsync(saved);

        FakeConnection resumed = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));
        await ResumeAsync(resumed, secret, saved.Snapshot.SessionToken);

        Assert.Equal("user-42", resumed.UserId);
    }

    [Fact]
    public async Task HandleAsync_WhenSnapshotHasUserId_RejoinsTheUsersGroup()
    {
        InMemoryGroupStore groups = new();
        InstanceManager.Instance.Register<IConnectionGroupRegistry>(groups);
        try
        {
            Bytes32 secret = NewSecret(0x6D);
            FakeConnection original = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()))
            {
                Secret = secret,
                Algorithm = CipherSuiteType.Chacha20Poly1305,
                UserId = "user-42"
            };
            SessionEntry saved = new SessionFactory().CreateSession(original);
            await _store.StoreAsync(saved);

            FakeConnection resumed = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));
            await ResumeAsync(resumed, secret, saved.Snapshot.SessionToken);

            // SendToUserAsync targets this group, so a resumed connection outside it would never receive user sends.
            Assert.Contains(resumed, groups.GetGroupMembers("__user_:user-42"));
        }
        finally
        {
            _ = InstanceManager.Instance.RemoveInstance(typeof(IConnectionGroupRegistry));
        }
    }

    [Fact]
    public async Task HandleAsync_WhenOriginalConnectionStillLive_ContinuesFromLiveSequencesAndClosesOriginal()
    {
        Bytes32 secret = NewSecret(0x3C);
        FakeConnection original = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()))
        {
            Secret = secret,
            Algorithm = CipherSuiteType.Chacha20Poly1305,
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(original, true);

        // The session is saved at handshake time, before any traffic.
        SessionEntry saved = new SessionFactory().CreateSession(original);
        await _store.StoreAsync(saved);

        // The original connection keeps exchanging frames after that save.
        for (uint seq = 1; seq <= SavedReceiveSequence; seq++)
        {
            original.Transport.ReceiveSequence.UpdateTo(seq);
        }

        for (uint i = 0; i < SavedSendSequence; i++)
        {
            _ = original.Transport.SendSequence.Next();
        }

        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.GetConnection(original.ConnectionId).Returns(original);

        FakeConnection resumed = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));
        resumed.Attributes[ConnectionAttributes.OwnerHub] = hub;

        await ResumeAsync(resumed, secret, saved.Snapshot.SessionToken);

        Assert.True(resumed.Secret == secret);
        for (uint seq = 1; seq <= SavedReceiveSequence; seq++)
        {
            Assert.False(resumed.Transport.ReceiveSequence.IsValid(seq, window: TcpWindow), $"seq {seq} must be rejected as replay");
        }

        Assert.True(resumed.Transport.ReceiveSequence.IsValid(SavedReceiveSequence + 1, window: TcpWindow));
        // Sending continues from the live counter (a sequenced resume response may take the next value).
        Assert.InRange(resumed.Transport.SendSequence.Current(), SavedSendSequence, SavedSendSequence + 1);
        Assert.True(original.Disconnected);

        // The session now lives on the resumed connection, so closing the original must not save it again.
        Assert.False(new DefaultSessionPersistencePolicy().ShouldPersist(original));
    }

    [Fact]
    public async Task HandleAsync_WhenSessionStoreFailsToSave_StillSendsTheResumeResponse()
    {
        Bytes32 secret = NewSecret(0x3E);
        await StoreSessionAsync(secret);

        FieldInfo field = typeof(SessionHandlers).GetField("s_sessionService", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? previous = field.GetValue(null);
        ISessionService failing = Substitute.For<ISessionService>();
        _ = failing.ConsumeAsync(Arg.Any<ulong>(), Arg.Any<Func<SessionEntry, bool>?>(), Arg.Any<CancellationToken>())
            .Returns(ci => _sessionService.ConsumeAsync(ci.ArgAt<ulong>(0), ci.ArgAt<Func<SessionEntry, bool>?>(1), ci.ArgAt<CancellationToken>(2)));
        _ = failing.SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new IOException("store down")));
        field.SetValue(null, failing);
        try
        {
            using FakeConnection resumed = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));

            // The token is consumed and the state restored before the save; a store failure used to escape and
            // leave the client without a response for a resume the server had already carried out.
            await ResumeAsync(resumed, secret);

            Assert.True(resumed.Secret == secret);
            Assert.Single(resumed.FakeTcp.SentMessages);
        }
        finally
        {
            field.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenOriginalConnectionStillLive_ResumesWithItsCurrentLevelUserAndAttributes()
    {
        Bytes32 secret = NewSecret(0x3D);
        FakeConnection original = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()))
        {
            Secret = secret,
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED,
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(original, true);

        // Saved at handshake time, before the application logged the user in.
        SessionEntry saved = new SessionFactory().CreateSession(original);
        await _store.StoreAsync(saved);

        AttributeKey roomKey = AttributeKey.FromName("resume.test.room");
        original.Level = PermissionLevel.USER;
        original.UserId = "alice";
        original.Attributes[roomKey] = "lobby";

        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.GetConnection(original.ConnectionId).Returns(original);

        FakeConnection resumed = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));
        resumed.Attributes[ConnectionAttributes.OwnerHub] = hub;

        await ResumeAsync(resumed, secret, saved.Snapshot.SessionToken);

        // The original is closed for good, so the resume must carry its current state, not the handshake snapshot.
        Assert.True(original.Disconnected);
        Assert.Equal(PermissionLevel.USER, resumed.Level);
        Assert.Equal("alice", resumed.UserId);
        Assert.True(resumed.Attributes.TryGetValue(roomKey, out object? room));
        Assert.Equal("lobby", room);
    }

    [Fact]
    public async Task HandleAsync_WhenOriginalConnectionClosesWhileTakenOver_RefusesResume()
    {
        Bytes32 secret = NewSecret(0x5D);
        FakeConnection stored = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()))
        {
            Secret = secret,
            Algorithm = CipherSuiteType.Chacha20Poly1305,
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(stored, true);
        SessionEntry saved = new SessionFactory().CreateSession(stored);
        await _store.StoreAsync(saved);

        // The hub still lists the original, but it is disposed by the time its counters are read.
        IConnection closing = Substitute.For<IConnection>();
        _ = closing.IsDisposed.Returns(false);
        _ = closing.Transport.Returns(_ => throw new ObjectDisposedException("connection"));
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.GetConnection(saved.Snapshot.SessionToken).Returns(closing);

        FakeConnection resumed = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));
        resumed.Attributes[ConnectionAttributes.OwnerHub] = hub;

        await ResumeAsync(resumed, secret, saved.Snapshot.SessionToken);

        // Its newest counters went with it, so the snapshot alone may be stale: the resume is refused.
        Assert.False(resumed.Secret == secret);
        closing.DidNotReceive().Disconnect(Arg.Any<string?>());
    }

    [Fact]
    public async Task HandleAsync_WhenResumed_SendsResponseEncryptedUnderSessionKey()
    {
        Bytes32 secret = NewSecret(0x6D);
        FakeConnection connection = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));

        await StoreSessionAsync(secret);
        await ResumeAsync(connection, secret);

        byte[] frame = Assert.Single(connection.FakeTcp.SentMessages);

        // The response proof is a MAC over the new token, so it must not be readable on the wire.
        long window = Clock.UnixSecondsNow() / 30;
        for (long w = window - 1; w <= window + 1; w++)
        {
            Assert.True(frame.AsSpan().IndexOf(ResponseProof(secret, connection.ConnectionId, w)) < 0, $"proof for window {w} is visible");
        }

        using BufferLease lease = BufferLease.CopyFrom(frame);
        IBufferLease current = lease;
        Assert.True(FramePipeline.TryProcessInbound(ref current, secret.AsSpan(), CipherSuiteType.Chacha20Poly1305, out uint? seq));
        try
        {
            Assert.Equal(SavedSendSequence + 1, seq);

            using SessionResume reply = SessionResume.Deserialize(current.Span);
            Assert.Equal(SessionResumeStage.RESPONSE, reply.Stage);
            Assert.Equal(ProtocolReason.NONE, reply.Reason);
            Assert.Equal(connection.ConnectionId, reply.SessionToken);
        }
        finally
        {
            if (!ReferenceEquals(current, lease))
            {
                current.Dispose();
            }
        }
    }

    [Fact]
    public async Task HandleAsync_WhenResumed_ResponseProofIsLabelledAndDiffersFromRequestForm()
    {
        Bytes32 secret = NewSecret(0x4F);
        FakeConnection connection = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));

        await StoreSessionAsync(secret);
        await ResumeAsync(connection, secret);

        byte[] frame = Assert.Single(connection.FakeTcp.SentMessages);
        using BufferLease lease = BufferLease.CopyFrom(frame);
        IBufferLease current = lease;
        Assert.True(FramePipeline.TryProcessInbound(ref current, secret.AsSpan(), CipherSuiteType.Chacha20Poly1305, out _));
        try
        {
            using SessionResume reply = SessionResume.Deserialize(current.Span);
            byte[] proof = reply.Proof.AsSpan().ToArray();
            long window = Clock.UnixSecondsNow() / 30;
            bool labelled = false;

            // A request-form proof for the new token would let a client's own request proof pass as a response.
            for (long w = window - 1; w <= window + 1; w++)
            {
                Assert.NotEqual(RequestProof(secret, connection.ConnectionId, w), proof);
                labelled |= proof.AsSpan().SequenceEqual(ResponseProof(secret, connection.ConnectionId, w));
            }

            Assert.True(labelled, "response proof must be HMAC(secret, label || token || window)");
        }
        finally
        {
            if (!ReferenceEquals(current, lease))
            {
                current.Dispose();
            }
        }
    }

    [Fact]
    public async Task HandleAsync_WhenSnapshotHasNoCipherSuite_RejectsAndKeepsToken()
    {
        Bytes32 secret = NewSecret(0x2E);
        FakeConnection original = new(new FakeTransport(new SequenceCounter(), new SequenceCounter())) { Secret = secret };
        SessionEntry saved = new SessionFactory().CreateSession(original);
        await _store.StoreAsync(saved);

        FakeConnection resumed = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));
        await ResumeAsync(resumed, secret, saved.Snapshot.SessionToken);

        Assert.True(resumed.Disconnected);
        Assert.True(resumed.Secret.IsZero);
        using SessionScope scope = await _store.ConsumeAsync(saved.Snapshot.SessionToken);
        Assert.True(scope.IsValid);
    }

    private static byte[] RequestProof(Bytes32 secret, ulong token, long window)
    {
        Span<byte> messageBytes = stackalloc byte[16];
        byte[] proof = new byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(messageBytes, token);
        BinaryPrimitives.WriteInt64LittleEndian(messageBytes[8..], window);
        HmacKeccak256.Compute(secret.AsSpan(), messageBytes, proof);
        return proof;
    }

    private static byte[] ResponseProof(Bytes32 secret, ulong token, long window)
    {
        ReadOnlySpan<byte> label = "nalix.resume.response"u8;
        Span<byte> messageBytes = stackalloc byte[label.Length + 16];
        byte[] proof = new byte[32];
        label.CopyTo(messageBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(messageBytes[label.Length..], token);
        BinaryPrimitives.WriteInt64LittleEndian(messageBytes[(label.Length + 8)..], window);
        HmacKeccak256.Compute(secret.AsSpan(), messageBytes, proof);
        return proof;
    }

    private static Bytes32 NewSecret(byte first)
    {
        byte[] bytes = new byte[Bytes32.Size];
        bytes[0] = first;
        bytes[1] = 0x42;
        return new Bytes32(bytes);
    }

    private async Task StoreSessionAsync(Bytes32 secret)
    {
        ObjectMap<AttributeKey, object> attributes = ObjectMap<AttributeKey, object>.Rent();
        attributes[ConnectionAttributes.SequenceState] = new ConnectionSequenceState
        {
            TcpSendSequence = SavedSendSequence,
            TcpReceiveSequence = SavedReceiveSequence,
        };

        SessionEntry entry = new(new SessionSnapshot
        {
            SessionToken = _sessionToken,
            Secret = secret,
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            ExpiresAtUnixMilliseconds = long.MaxValue,
            Attributes = attributes,
        }, connectionId: 0UL);

        await _store.StoreAsync(entry);
    }

    private async Task ResumeAsync(FakeConnection connection, Bytes32 secret, ulong? sessionToken = null)
    {
        ulong token = sessionToken ?? _sessionToken;
        using SessionResume request = new();
        request.Initialize(SessionResumeStage.REQUEST, token);

        request.Proof = new Bytes32(RequestProof(secret, token, Clock.UnixSecondsNow() / 30));

        PacketContext<SessionResume> context = PacketContextFactory.Create(request, connection, encryptedOnWire: false);
        await SessionHandlers.HandleAsync(context);
    }
}
