// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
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
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Internal.Sessions;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Handlers;

/// <summary>Resumes that meet the original connection while it closes, or while its session is being saved.</summary>
[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SessionHandlersResumeClosingTests : IDisposable
{
    private const uint Traffic = 9;
    private const uint TcpWindow = 32;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(15);
    private static readonly AttributeKey s_roomKey = AttributeKey.FromName("resume.closing.room");

    private readonly GatedSessionStore _store = new();
    private readonly SessionService _sessionService;
    private readonly ConnectionHub _hub = new();
    private readonly ManualResetEventSlim _closeReached = new();
    private readonly ManualResetEventSlim _closeReleased = new(initialState: true);
    private readonly SessionPersistenceObserver _observer;

    public SessionHandlersResumeClosingTests()
    {
        _sessionService = new SessionService(store: _store);
        InstanceManager.Instance.Register<ISessionService>(_sessionService);
        SessionHandlers.__InitializeDependencies();

        // Subscribed before the observer: holds a close after the hub dropped the connection and before the final save.
        _hub.ConnectionUnregistered += closed =>
        {
            _closeReached.Set();
            _ = _closeReleased.Wait(s_timeout);
        };
        _observer = new SessionPersistenceObserver(_hub, _sessionService);
    }

    public void Dispose()
    {
        _closeReleased.Set();
        _store.Release();
        _observer.Dispose();
        _hub.Dispose();
        _ = InstanceManager.Instance.RemoveInstance(typeof(ISessionService));
        _sessionService.Dispose();
        _closeReached.Dispose();
        _closeReleased.Dispose();
    }

    [Fact]
    public async Task HandleAsync_WhenOriginalIsClosing_ContinuesFromItsLastSequences()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        Task close = this.HoldClose(original);

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId);
        _closeReleased.Set();
        await close.WaitAsync(s_timeout);

        AssertContinues(resumed, secret);
    }

    [Fact]
    public async Task HandleAsync_AfterResume_OldTokenIsUnknown()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        Task close = this.HoldClose(original);

        await ResumeAsync(this.NewConnection(), secret, original.ConnectionId);
        _closeReleased.Set();
        await close.WaitAsync(s_timeout);

        Assert.False(await _store.ContainsAsync(original.ConnectionId));

        FakeConnection second = this.NewConnection();
        await ResumeAsync(second, secret, original.ConnectionId);
        Assert.True(second.Secret.IsZero);
    }

    [Fact]
    public async Task HandleAsync_WhenFinalSaveIsPending_ContinuesFromTheFinalState()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        _store.HoldSaves = true;
        original.RaiseConnectionClosed();

        FakeConnection resumed = this.NewConnection();
        Task resume = ResumeAsync(resumed, secret, original.ConnectionId);
        Assert.False(resume.IsCompleted);
        _store.Release();
        await resume.WaitAsync(s_timeout);

        AssertContinues(resumed, secret);
        Assert.False(await _store.ContainsAsync(original.ConnectionId));
    }

    [Fact]
    public async Task HandleAsync_WhenFinalSaveStaysPending_RefusesAndOldTokenStaysUnknown()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        _store.HoldSaves = true;
        original.RaiseConnectionClosed();

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId).WaitAsync(s_timeout);
        _store.Release();

        Assert.True(resumed.Secret.IsZero);
        Assert.True(resumed.Disconnected);
        await WaitUntilAbsentAsync(original.ConnectionId);
    }

    [Fact]
    public async Task HandleAsync_WhenEarlierSaveCompletesAfterResume_OldTokenIsUnknown()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        _store.HoldSaves = true;
        Task save = SessionSaving.SaveIgnoringFailureAsync(_sessionService, original, "test").AsTask();
        _store.HoldSaves = false; // Only that one save stays in flight.
        Exchange(original);

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId).WaitAsync(s_timeout);
        _store.Release();
        await save.WaitAsync(s_timeout);

        AssertContinues(resumed, secret);
        await WaitUntilAbsentAsync(original.ConnectionId);
    }

    [Fact]
    public async Task HandleAsync_WhenOriginalClosesDuringTheRead_ContinuesFromItsLastSequences()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        _store.BeforeConsume = original.RaiseConnectionClosed;

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId).WaitAsync(s_timeout);

        AssertContinues(resumed, secret);
        await WaitUntilAbsentAsync(original.ConnectionId);
    }

    [Fact]
    public async Task HandleAsync_WhenFinalSaveFails_RefusesResume()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        _store.FailSaves = true;
        original.RaiseConnectionClosed();
        _store.FailSaves = false;

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId).WaitAsync(s_timeout);

        Assert.True(resumed.Secret.IsZero);
        Assert.True(resumed.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_WhenTwoRequestsOverlapAClose_ResumesExactlyOne(bool firstReadHasRun)
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstReads = 0;

        // The first request is held in its first read; a later read of its own waits until the second is answered.
        Func<string?, Task> hold = async caller =>
        {
            if (caller == "first" && Interlocked.Increment(ref firstReads) == 1)
            {
                reached.SetResult();
                await released.Task;
            }
        };
        _store.BeforeRead = async caller =>
        {
            if (!firstReadHasRun)
            {
                await hold(caller);
            }

            if (caller == "first" && Volatile.Read(ref firstReads) > 1)
            {
                await secondDone.Task;
            }
        };
        _store.AfterRead = firstReadHasRun ? hold : null;

        FakeConnection first = this.NewConnection();
        Task resumeFirst = ResumeAsAsync("first", first, secret, original.ConnectionId);
        await reached.Task.WaitAsync(s_timeout);
        original.RaiseConnectionClosed();

        FakeConnection second = this.NewConnection();
        Task resumeSecond = ResumeAsAsync("second", second, secret, original.ConnectionId);
        released.SetResult();
        await resumeSecond.WaitAsync(s_timeout);
        secondDone.SetResult();
        await resumeFirst.WaitAsync(s_timeout);

        AssertContinues(first, secret);
        Assert.True(second.Secret.IsZero);
        await WaitUntilAbsentAsync(original.ConnectionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_WhenFinalSaveCompletesDuringARefusedResume_OldTokenIsUnknown(bool removalFails)
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        _store.HoldSaves = true;
        original.RaiseConnectionClosed();
        (Task reached, TaskCompletionSource answer) = this.HoldAnswer(read: 1);

        FakeConnection resumed = this.NewConnection();
        Task resume = ResumeAsync(resumed, secret, original.ConnectionId);
        await reached.WaitAsync(s_timeout);
        _store.Release();
        await WaitUntilStoredAsync(original.ConnectionId);

        // The same request again, while the first one is still waiting for its answer.
        FakeConnection repeated = this.NewConnection();
        await ResumeAsync(repeated, secret, original.ConnectionId).WaitAsync(s_timeout);
        _store.FailRemovals = removalFails;
        answer.SetResult();
        await resume.WaitAsync(s_timeout);
        _store.FailRemovals = false;

        Assert.True(resumed.Secret.IsZero);
        Assert.True(repeated.Secret.IsZero);
        await this.AssertRefusedAsync(secret, original.ConnectionId);
        if (!removalFails)
        {
            await WaitUntilAbsentAsync(original.ConnectionId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_WhenFinalSaveCompletesDuringASecondRead_OldTokenIsUnknown(bool removalFails)
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        _store.BeforeConsume = () =>
        {
            _store.HoldSaves = true;
            original.RaiseConnectionClosed();
        };
        (Task reached, TaskCompletionSource answer) = this.HoldAnswer(read: 2);

        FakeConnection resumed = this.NewConnection();
        Task resume = ResumeAsync(resumed, secret, original.ConnectionId);
        await reached.WaitAsync(s_timeout);
        _store.Release();
        await WaitUntilStoredAsync(original.ConnectionId);
        _store.FailRemovals = removalFails;
        answer.SetResult();
        await resume.WaitAsync(s_timeout);
        _store.FailRemovals = false;

        Assert.True(resumed.Secret.IsZero);
        await this.AssertRefusedAsync(secret, original.ConnectionId);
        if (!removalFails)
        {
            await WaitUntilAbsentAsync(original.ConnectionId);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenReadFailsAfterGivingUp_OldTokenIsUnknown()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        _store.HoldSaves = true;
        original.RaiseConnectionClosed();
        _store.AfterRead = _ => Task.FromException(new IOException("store down"));

        _ = await Assert.ThrowsAsync<IOException>(() => ResumeAsync(this.NewConnection(), secret, original.ConnectionId).WaitAsync(s_timeout));
        _store.AfterRead = null;
        _store.Release();

        await this.AssertRefusedAsync(secret, original.ConnectionId);
        await WaitUntilAbsentAsync(original.ConnectionId);
    }

    [Fact]
    public async Task HandleAsync_WhenRemovalFailsAmongManyLiveSessions_RefusesResume()
    {
        int limit = SessionLedger.KeptLimit;
        // Room for one more kept entry, and more live entries than that.
        SessionLedger.KeptLimit = SessionLedger.KeptCount + 1;
        try
        {
            int live = SessionLedger.KeptLimit + 1;
            for (int i = 0; i < live; i++)
            {
                _ = await this.EstablishAsync();
            }

            (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
            Exchange(original);
            _store.FailRemovals = true;
            original.RaiseConnectionClosed();
            _store.FailRemovals = false;

            Assert.Equal(SessionLedger.KeptLimit, SessionLedger.KeptCount);
            await this.AssertRefusedAsync(secret, original.ConnectionId);
        }
        finally
        {
            SessionLedger.KeptLimit = limit;
        }
    }

    [Fact]
    public async Task HandleAsync_WhenOriginalWasDestroyedWithoutCloseEvent_RefusesResume()
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        original.DestroyWithoutCloseEvent();

        await this.AssertRefusedAsync(secret, original.ConnectionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_WhenProofIsInvalid_ChangesNothing(bool closing)
    {
        (FakeConnection original, Bytes32 secret) = await this.EstablishAsync();
        Exchange(original);
        Task close = closing ? this.HoldClose(original) : Task.CompletedTask;

        FakeConnection other = this.NewConnection();
        await ResumeAsync(other, NewSecret(0x11), original.ConnectionId);
        Assert.True(other.Secret.IsZero);
        Assert.False(original.Disconnected);

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, original.ConnectionId);
        _closeReleased.Set();
        await close.WaitAsync(s_timeout);

        AssertContinues(resumed, secret);
    }

    [Fact]
    public async Task HandleAsync_WhenNoConnectionInProcess_ResumesFromTheStoredCopy()
    {
        Bytes32 secret = NewSecret(0x21);
        FakeConnection elsewhere = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()))
        {
            Secret = secret,
            Algorithm = CipherSuiteType.Chacha20Poly1305,
        };
        Exchange(elsewhere);
        await _store.StoreAsync(new SessionFactory().CreateSession(elsewhere));

        FakeConnection resumed = this.NewConnection();
        await ResumeAsync(resumed, secret, elsewhere.ConnectionId);

        AssertContinues(resumed, secret);
    }

    private async Task AssertRefusedAsync(Bytes32 secret, ulong token)
    {
        FakeConnection connection = this.NewConnection();
        await ResumeAsync(connection, secret, token).WaitAsync(s_timeout);

        Assert.True(connection.Secret.IsZero);
        Assert.True(connection.Disconnected);
    }

    /// <summary>Holds the answer of the given read, counted from 1.</summary>
    private (Task Reached, TaskCompletionSource Answer) HoldAnswer(int read)
    {
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        _store.AfterRead = async _ =>
        {
            if (Interlocked.Increment(ref reads) == read)
            {
                reached.SetResult();
                await answer.Task;
            }
        };

        return (reached.Task, answer);
    }

    private async Task WaitUntilStoredAsync(ulong token)
    {
        using CancellationTokenSource deadline = new(s_timeout);
        while (!await _store.ContainsAsync(token))
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static async Task ResumeAsAsync(string caller, FakeConnection connection, Bytes32 secret, ulong token)
    {
        GatedSessionStore.Caller.Value = caller;
        await ResumeAsync(connection, secret, token);
    }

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

    /// <summary>Traffic and a login after the last save.</summary>
    private static void Exchange(FakeConnection connection)
    {
        for (uint seq = 1; seq <= Traffic; seq++)
        {
            connection.Transport.ReceiveSequence.UpdateTo(seq);
            _ = connection.Transport.SendSequence.Next();
        }

        connection.Level = PermissionLevel.USER;
        connection.UserId = "alice";
        connection.Attributes[s_roomKey] = "lobby";
    }

    private Task HoldClose(FakeConnection original)
    {
        _closeReleased.Reset();
        Task close = Task.Run(original.RaiseConnectionClosed);
        Assert.True(_closeReached.Wait(s_timeout));
        return close;
    }

    private static void AssertContinues(FakeConnection resumed, Bytes32 secret)
    {
        Assert.True(resumed.Secret == secret);
        Assert.False(resumed.Transport.ReceiveSequence.IsValid(Traffic, window: TcpWindow));
        Assert.True(resumed.Transport.ReceiveSequence.IsValid(Traffic + 1, window: TcpWindow));
        Assert.True(resumed.Transport.SendSequence.Current() >= Traffic);
        Assert.Equal(PermissionLevel.USER, resumed.Level);
        Assert.Equal("alice", resumed.UserId);
        Assert.True(resumed.Attributes.TryGetValue(s_roomKey, out object? room));
        Assert.Equal("lobby", room);
    }

    private async Task WaitUntilAbsentAsync(ulong token)
    {
        using CancellationTokenSource deadline = new(s_timeout);
        while (await _store.ContainsAsync(token))
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static Bytes32 NewSecret(byte first)
    {
        byte[] bytes = new byte[Bytes32.Size];
        bytes[0] = first;
        bytes[1] = 0x42;
        return new Bytes32(bytes);
    }

    private static async Task ResumeAsync(FakeConnection connection, Bytes32 secret, ulong token)
    {
        using SessionResume request = new();
        request.Initialize(SessionResumeStage.REQUEST, token);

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
