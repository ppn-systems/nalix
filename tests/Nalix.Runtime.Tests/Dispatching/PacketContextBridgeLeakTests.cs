// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Dispatching;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching;

/// <summary>
/// Area 5 (pooling leaks): <see cref="PacketContextBridge"/> rents a strongly-typed
/// <see cref="PacketContext{TPacket}"/> from the shared pool and must (a) never dispose the
/// borrowed packet on Return (ownership stays with the base context per PacketContextBridge.cs:39-40),
/// and (b) fully clear the previous rental's Connection/Attributes/CancellationToken references on
/// ResetForPool so a returned instance cannot pin a stale <see cref="IConnection"/> alive via the pool.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PacketContextBridgeLeakTests
{
    [Fact]
    public void Create_WithNullBaseContext_ThrowsArgumentNullException()
    {
        Action act = () => PacketContextBridge.Create<TestPacket, TestPacket>(null!, new TestPacket());
        _ = act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Return_WhenBridgeReturned_DoesNotDisposeBorrowedPacket()
    {
        TestPacket packet = new();
        PacketContext<TestPacket> baseContext = RentInitializedBaseContext();

        PacketContext<TestPacket> bridge = PacketContextBridge.Create(baseContext, packet);

        PacketContextBridge.Return(bridge);

        _ = packet.Disposed.Should().BeFalse(
            "PacketContextBridge.Return must not dispose the borrowed packet — the base context retains ownership");

        baseContext.Dispose();
    }

    [Fact]
    public void Create_AfterPreviousBridgeReturned_DoesNotRetainStaleConnection()
    {
        PacketContext<TestPacket> baseContext1 = RentInitializedBaseContext();
        FakeConnection firstConnection = (FakeConnection)baseContext1.Connection;

        PacketContext<TestPacket> bridge1 = PacketContextBridge.Create(baseContext1, new TestPacket());
        PacketContextBridge.Return(bridge1);
        baseContext1.Dispose();

        // Rent again — if the pool hands back the same underlying instance without clearing fields,
        // a bridge that is initialized a second time must not observably retain the first connection.
        PacketContext<TestPacket> baseContext2 = RentInitializedBaseContext();
        PacketContext<TestPacket> bridge2 = PacketContextBridge.Create(baseContext2, new TestPacket());

        _ = bridge2.Connection.Should().NotBeSameAs(firstConnection,
            "a freshly-created bridge context must reflect the new base context's connection, not a stale one");

        PacketContextBridge.Return(bridge2);
        baseContext2.Dispose();
    }

    /// <summary>
    /// Area 5 stress: 200 seeded-random Create/Return round trips (varying whether Return is called
    /// promptly) must never crash, double-return, or leave the pool in a state that throws on next Get.
    /// </summary>
    [Fact]
    [Trait("Category", "Stress")]
    public async Task CreateAndReturn_UnderHighConcurrency_CompletesAllRoundTrips()
    {
        const int seed = 20260704;
        const int iterations = 200;
        System.Random rng = new(seed);
        int completed = 0;

        Task[] tasks = new Task[iterations];
        for (int i = 0; i < iterations; i++)
        {
            int delayTicks = rng.Next(0, 5);
            tasks[i] = Task.Run(() =>
            {
                for (int s = 0; s < delayTicks; s++)
                {
                    Thread.SpinWait(1);
                }

                PacketContext<TestPacket> baseContext = RentInitializedBaseContext();
                PacketContext<TestPacket> bridge = PacketContextBridge.Create(baseContext, new TestPacket());
                PacketContextBridge.Return(bridge);
                baseContext.Dispose();
                _ = Interlocked.Increment(ref completed);
            });
        }

        await Task.WhenAll(tasks);

        completed.Should().Be(iterations,
            $"seed={seed}: all {iterations} concurrent Create/Return round trips must complete without leaking or corrupting the shared pool");
    }

    /// <summary>
    /// The dispatcher cancels a stream response through the token it passes to <c>GetAsyncEnumerator</c>. A bridged
    /// stream handler's own enumerable must receive that token, as an unbridged one does.
    /// </summary>
    [Fact]
    public async Task WrapStream_WhenEnumeratedWithToken_PassesTheTokenToTheSource()
    {
        PacketContext<TestPacket> baseContext = RentInitializedBaseContext();
        PacketContext<TestPacket> bridge = PacketContextBridge.Create(baseContext, new TestPacket());
        TokenRecordingStream source = new();
        using CancellationTokenSource cts = new();

        IAsyncEnumerator<int> enumerator = PacketContextBridge.WrapStream(source, bridge).GetAsyncEnumerator(cts.Token);
        try
        {
            (await enumerator.MoveNextAsync()).Should().BeTrue();
            enumerator.Current.Should().Be(7);
            (await enumerator.MoveNextAsync()).Should().BeFalse();
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        source.ReceivedToken.CanBeCanceled.Should().BeTrue("the wrapper must hand the caller's token on to the handler's stream");
        cts.Cancel();
        source.ReceivedToken.IsCancellationRequested.Should().BeTrue();

        baseContext.Dispose();
    }

    /// <summary>
    /// A bridged stream that waits for its next item (here a channel reader) must stop when the dispatch cancels
    /// the enumeration, and the bridge context must still be returned.
    /// </summary>
    [Fact]
    public async Task WrapStream_WhenCancelledWhileWaitingForAnItem_StopsAndReturnsTheBridgeContext()
    {
        PacketContext<TestPacket> baseContext = RentInitializedBaseContext();
        PacketContext<TestPacket> bridge = PacketContextBridge.Create(baseContext, new TestPacket());
        Channel<int> channel = Channel.CreateUnbounded<int>();
        using CancellationTokenSource cts = new();

        IAsyncEnumerator<int> enumerator = PacketContextBridge.WrapStream(channel.Reader.ReadAllAsync(), bridge)
                                                             .GetAsyncEnumerator(cts.Token);

        // The full suite can leave the thread pool more than twenty seconds behind, and the cancellation reaches the
        // pending MoveNextAsync through it. The deadline only ends a hung test.
        TimeSpan deadline = TimeSpan.FromSeconds(60);
        Task<bool>? next = null;
        try
        {
            next = enumerator.MoveNextAsync().AsTask();
            next.IsCompleted.Should().BeFalse("the channel holds no item yet");

            cts.Cancel();

            Func<Task> act = () => next.WaitAsync(deadline);
            _ = await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            // An iterator cannot be disposed while MoveNextAsync is pending: end the stream first, so that a failure
            // above is reported instead of the NotSupportedException from DisposeAsync.
            _ = channel.Writer.TryComplete();
            if (next is not null)
            {
                _ = await Task.WhenAny(next).WaitAsync(deadline);
            }

            await enumerator.DisposeAsync();
        }

        bridge.Connection.Should().BeNull("the bridge context goes back to the pool once the stream ends");

        baseContext.Dispose();
    }

    private static PacketContext<TestPacket> RentInitializedBaseContext()
    {
        PacketContext<TestPacket> context = ObjectPoolManager.Shared.Get<PacketContext<TestPacket>>();
        PacketMetadata metadata = new(
            opCode: new PacketOpcodeAttribute((ushort)1),
            timeout: null,
            permission: null,
            encryption: null,
            rateLimit: null);

        context.Initialize(
            packet: new TestPacket(),
            connection: new FakeConnection(),
            descriptor: metadata,
            encryptedOnWire: false,
            ownsPacket: true);

        return context;
    }

    private sealed class TokenRecordingStream : IAsyncEnumerable<int>
    {
        public CancellationToken ReceivedToken { get; private set; }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            this.ReceivedToken = cancellationToken;
            return new SingleItemEnumerator();
        }

        private sealed class SingleItemEnumerator : IAsyncEnumerator<int>
        {
            private bool _moved;

            public int Current => 7;

            public ValueTask<bool> MoveNextAsync()
            {
                bool hasItem = !_moved;
                _moved = true;
                return new ValueTask<bool>(hasItem);
            }

            public ValueTask DisposeAsync() => default;
        }
    }

    private sealed class TestPacket : IPacket, IDisposable
    {
        public bool Disposed { get; private set; }
        public int Length => 0;
        public PacketHeader Header { get; set; }
        public byte[] Serialize() => [];
        public int Serialize(Span<byte> buffer) => 0;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeConnection : IConnection
    {
        public bool IsDisposed { get; private set; }
        public ulong ConnectionId => 1;
        public string? UserId { get; set; }
        public long UpTime => 0;
        public long LastPingTime => 0;
        public bool ExcludeFromIdleTimeout { get; set; }
        public IOpCodeExtractor PacketClassifier => null!;
        public INetworkEndpoint NetworkEndpoint => null!;
        public IObjectMap<AttributeKey, object> Attributes { get; } = ObjectMap<AttributeKey, object>.Rent();
        public System.Collections.Concurrent.ConcurrentDictionary<ushort, object> RateLimitCache { get; } = new();
        public Bytes32 Secret { get; set; }
        public PermissionLevel Level { get; set; }
        public CipherSuiteType Algorithm { get; set; }

        public IConnection.ITransport Transport => null!;

        public event EventHandler<IConnectionEventArgs>? ConnectionClosed { add { } remove { } }
        public event EventHandler<IConnectionEventArgs>? MessageProcessing { add { } remove { } }
        public event EventHandler<IConnectionEventArgs>? MessageProcessed { add { } remove { } }

        public void Disconnect(string? reason = null) { }
        public void Dispose() => IsDisposed = true;
        public int ErrorCount => 0;
        public void IncrementErrorCount() { }

        public int IdleTimeoutMs { get; set; } = 60000;
        public void UpdateIdleTimeout(int newTimeoutMs) => IdleTimeoutMs = newTimeoutMs;
    }
}
