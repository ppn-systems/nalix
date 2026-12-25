// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security.Hashing;
using Nalix.Environment.Sequencing;
using Nalix.Environment.Time;
using Nalix.Framework.Injection;
using Nalix.Network.Connections;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Handlers;

/// <summary>What one resume request adds to the consume counters of the session report.</summary>
[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SessionHandlersResumeCountingTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(15);

    private readonly GatedSessionStore _store = new();
    private readonly SessionService _sessionService;
    private readonly ConnectionHub _hub = new();
    private readonly SessionPersistenceObserver _observer;

    public SessionHandlersResumeCountingTests()
    {
        _sessionService = new SessionService(store: _store);
        InstanceManager.Instance.Register<ISessionService>(_sessionService);
        SessionHandlers.__InitializeDependencies();
        _observer = new SessionPersistenceObserver(_hub, _sessionService);
    }

    public void Dispose()
    {
        _store.Release();
        _observer.Dispose();
        _hub.Dispose();
        _ = InstanceManager.Instance.RemoveInstance(typeof(ISessionService));
        _sessionService.Dispose();
    }

    [Fact]
    public async Task HandleAsync_WhenRestored_CountsOneSuccess()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId);

        Assert.True(resumed.Secret == secret);
        this.AssertCounts(attempted: 1, succeeded: 1);
    }

    [Fact]
    public async Task HandleAsync_WhenTokenIsUnknown_CountsOneFailure()
    {
        await ResumeAsync(this.NewConnection(), NewSecret(0x42), token: 987_654UL);

        this.AssertCounts(attempted: 1, succeeded: 0);
    }

    [Fact]
    public async Task HandleAsync_WhenStoredCopyExpired_CountsOneFailure()
    {
        Bytes32 secret = NewSecret(0x42);
        await _store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 77, Secret = secret, ExpiresAtUnixMilliseconds = 1 }, 77));

        await ResumeAsync(this.NewConnection(), secret, token: 77);

        this.AssertCounts(attempted: 1, succeeded: 0);
    }

    [Fact]
    public async Task HandleAsync_WhenTokenWasUsed_CountsOneFailureWithoutARead()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        _store.AfterRead = async _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                reached.SetResult();
                await answer.Task;
            }
        };

        Task first = ResumeAsync(this.NewConnection(), secret, original.ConnectionId);
        await reached.Task.WaitAsync(s_timeout);

        // The first request holds the token now: this one is refused before the service is asked.
        FakeConnection replay = this.NewConnection();
        await ResumeAsync(replay, secret, original.ConnectionId).WaitAsync(s_timeout);

        Assert.True(replay.Secret.IsZero);
        Assert.Equal(1, reads);
        this.AssertCounts(attempted: 1, succeeded: 0);

        answer.SetResult();
        await first.WaitAsync(s_timeout);

        this.AssertCounts(attempted: 2, succeeded: 1);
    }

    [Fact]
    public async Task HandleAsync_WhenProofIsInvalid_CountsOneFailure()
    {
        (FakeConnection original, _) = await this.EstablishAsync();

        await ResumeAsync(this.NewConnection(), NewSecret(0x11), original.ConnectionId);

        this.AssertCounts(attempted: 1, succeeded: 0);
    }

    [Fact]
    public async Task HandleAsync_WhenOriginalClosesDuringTheRead_CountsOneSuccessForBothReads()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        int reads = 0;
        _store.AfterRead = caller =>
        {
            _ = Interlocked.Increment(ref reads);
            return Task.CompletedTask;
        };
        _store.BeforeConsume = original.RaiseConnectionClosed;

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId).WaitAsync(s_timeout);

        Assert.Equal(2, reads);
        Assert.True(resumed.Secret == secret);
        this.AssertCounts(attempted: 1, succeeded: 1);
    }

    [Fact]
    public async Task HandleAsync_WhenRefusedAfterTheRead_CountsOneFailure()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        int reads = 0;
        _store.AfterRead = caller =>
        {
            _ = Interlocked.Increment(ref reads);
            return Task.CompletedTask;
        };
        original.DestroyWithoutCloseEvent();

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId).WaitAsync(s_timeout);

        Assert.Equal(1, reads);
        Assert.True(resumed.Secret.IsZero);
        this.AssertCounts(attempted: 1, succeeded: 0);
    }

    [Fact]
    public async Task HandleAsync_WhenTheStoreThrows_CountsOneFailure()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        _store.AfterRead = _ => Task.FromException(new IOException("store down"));

        _ = await Assert.ThrowsAsync<IOException>(() => ResumeAsync(this.NewConnection(), secret, original.ConnectionId));

        this.AssertCounts(attempted: 1, succeeded: 0);
    }

    [Fact]
    public async Task HandleAsync_WhenAlreadyEstablished_CountsNothing()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();

        await ResumeAsync(original, secret, original.ConnectionId);

        this.AssertCounts(attempted: 0, succeeded: 0);
    }

    [Fact]
    public async Task HandleAsync_WhenStageIsNotRequest_CountsNothing()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();

        await ResumeAsync(this.NewConnection(), secret, original.ConnectionId, SessionResumeStage.RESPONSE);

        this.AssertCounts(attempted: 0, succeeded: 0);
    }

    private void AssertCounts(long attempted, long succeeded)
        => Assert.Equal((attempted, succeeded, attempted - succeeded), SessionReport.Consumes(_sessionService));

    private async Task<(FakeConnection Original, Bytes32 Secret)> EstablishAsync()
    {
        Bytes32 secret = NewSecret(0x42);
        FakeConnection original = this.NewConnection();
        original.Secret = secret;
        original.Algorithm = CipherSuiteType.Chacha20Poly1305;
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(original, true);
        _hub.RegisterConnection(original);
        await SessionSaving.SaveIgnoringFailureAsync(_sessionService, original, "test");
        return (original, secret);
    }

    private FakeConnection NewConnection()
    {
        FakeConnection connection = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()));
        connection.Attributes[ConnectionAttributes.OwnerHub] = _hub;
        return connection;
    }

    private static Bytes32 NewSecret(byte first)
    {
        byte[] bytes = new byte[Bytes32.Size];
        bytes[0] = first;
        bytes[1] = 0x42;
        return new Bytes32(bytes);
    }

    private static async Task ResumeAsync(
        FakeConnection connection, Bytes32 secret, ulong token, SessionResumeStage stage = SessionResumeStage.REQUEST)
    {
        using SessionResume request = new();
        request.Initialize(stage, token);

        Span<byte> message = stackalloc byte[16];
        Span<byte> proof = stackalloc byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(message, token);
        BinaryPrimitives.WriteInt64LittleEndian(message[8..], Clock.UnixSecondsNow() / 30);
        HmacKeccak256.Compute(secret.AsSpan(), message, proof);
        request.Proof = new Bytes32(proof);

        PacketContext<SessionResume> context = PacketContextFactory.Create(request, connection, encryptedOnWire: false);
        await SessionHandlers.HandleAsync(context);
    }
}
