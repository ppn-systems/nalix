// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using FluentAssertions;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching.Options;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PacketDispatchOptionsTimeoutLifetimeTests
{
    /// <summary>
    /// After a timeout the pipeline returns early, but the handler body is still running and still holds its
    /// context. The pooled context must not be recycled for another connection until the handler finishes.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerOutlivesTimeout_ContextIsNotRecycledToAnotherConnection()
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>()
            .WithMiddleware(new TimeoutMiddleware());

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<object?> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        PacketHandler<IPacket> slow = PacketHandlerFactory.CreateDescriptor<IPacket>(
            async (_, c) =>
            {
                await gate.Task;
                try
                {
                    observed.TrySetResult(c.Connection);
                }
                catch (Exception ex)
                {
                    observed.TrySetResult(ex);
                }

                return null;
            },
            timeoutMs: 50);

        PacketHandler<IPacket> cheap = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => new ValueTask<object?>((object?)null));

        FakeConnection connA = new();
        FakeConnection connB = new();
        try
        {
            Task dispatchA = options.ExecuteResolvedHandlerAsync(
                slow, new TestPacket(), connA, encryptedOnWire: false).AsTask();

            // Wait until the timeout fired and the TIMEOUT directive went out. A deadline rather than 200 turns of
            // Task.Delay(10): with the thread pool starved by the rest of the suite, two seconds were not always enough.
            long deadline = System.Environment.TickCount64 + 30_000;
            while (connA.FakeTcp.SentMessages.Count == 0 && System.Environment.TickCount64 < deadline)
            {
                await Task.Delay(10);
            }

            connA.FakeTcp.SentMessages.Should().NotBeEmpty();

            await Task.Delay(100); // let the pipeline unwind after the timeout

            // Another connection dispatches while A's handler is still running.
            await options.ExecuteResolvedHandlerAsync(
                cheap, new TestPacket(), connB, encryptedOnWire: false).AsTask();

            gate.SetResult();
            object? seen = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dispatchA.WaitAsync(TimeSpan.FromSeconds(5));

            seen.Should().BeSameAs(connA, "a handler that outlived its timeout must still see its own connection");
        }
        finally
        {
            gate.TrySetResult();
            connA.Dispose();
            connB.Dispose();
        }
    }

    /// <summary>
    /// When the dispatch token is cancelled while the handler is still running, the dispatch stops waiting and the
    /// packet the handler returns later is never sent. It must still be released, as a sent response would be.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerReturnsAfterCancellation_ReleasesReturnedPacket()
    {
        PacketDispatchOptions<IPacket> options = new();
        TaskCompletionSource<object?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketHandler<IPacket> slow = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => new ValueTask<object?>(result.Task));

        DisposeCountingPacket response = new();
        FakeConnection connection = new();
        using CancellationTokenSource cts = new();
        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                slow, new TestPacket(), connection, encryptedOnWire: false, cts.Token).AsTask();

            await cts.CancelAsync();
            result.SetResult(response);

            Func<Task> act = () => dispatch.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await act.Should().ThrowAsync<OperationCanceledException>();

            response.DisposeCount.Should().Be(1, "a response the dispatch abandoned must not leak");
            connection.FakeTcp.SentMessages.Should().BeEmpty();
        }
        finally
        {
            result.TrySetResult(null);
            connection.Dispose();
        }
    }

    /// <summary>
    /// The context owns and releases the request packet, so a handler that returns its own request after the
    /// dispatch stopped waiting must not have that packet released a second time.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerReturnsRequestAfterCancellation_ReleasesRequestOnce()
    {
        PacketDispatchOptions<IPacket> options = new();
        TaskCompletionSource<object?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketHandler<IPacket> slow = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => new ValueTask<object?>(result.Task));

        DisposeCountingPacket request = new();
        FakeConnection connection = new();
        using CancellationTokenSource cts = new();
        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                slow, request, connection, encryptedOnWire: false, cts.Token).AsTask();

            await cts.CancelAsync();
            result.SetResult(request);

            Func<Task> act = () => dispatch.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await act.Should().ThrowAsync<OperationCanceledException>();

            request.DisposeCount.Should().Be(1);
        }
        finally
        {
            result.TrySetResult(null);
            connection.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerReturnsNonDisposableAfterCancellation_CompletesDispatch(bool returnsNull)
    {
        PacketDispatchOptions<IPacket> options = new();
        TaskCompletionSource<object?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketHandler<IPacket> slow = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => new ValueTask<object?>(result.Task));

        FakeConnection connection = new();
        using CancellationTokenSource cts = new();
        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                slow, new TestPacket(), connection, encryptedOnWire: false, cts.Token).AsTask();

            await cts.CancelAsync();
            result.SetResult(returnsNull ? null : new TestPacket());

            Func<Task> act = () => dispatch.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await act.Should().ThrowAsync<OperationCanceledException>();

            connection.FakeTcp.SentMessages.Should().BeEmpty();
        }
        finally
        {
            result.TrySetResult(null);
            connection.Dispose();
        }
    }

    /// <summary>
    /// Same lifetime rule when the timeout fires while the handler is still in its synchronous part: the whole
    /// pipeline can then finish synchronously (timeout caught, directive sent inline) while the handler's task is
    /// still pending, and the context must still wait for that task.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenTimeoutFiresDuringSynchronousPart_ContextIsNotRecycledToAnotherConnection()
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>()
            .WithMiddleware(new TimeoutMiddleware());

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<object?> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The full suite can leave the thread pool more than ten seconds behind: the timeout and the handler's
        // continuation both wait for a pool thread. The deadline only ends a hung test.
        TimeSpan deadline = TimeSpan.FromSeconds(60);
        bool cancelledBeforeFirstAwait = false;

        PacketHandler<IPacket> slow = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, c) =>
            {
                // Hold the synchronous part until the timeout has cancelled the token, so it is already cancelled
                // when the dispatcher starts waiting on this handler.
                cancelledBeforeFirstAwait = c.CancellationToken.WaitHandle.WaitOne(deadline);
                return new ValueTask<object?>(ContinueAsync(c));
            },
            timeoutMs: 50);

        async Task<object?> ContinueAsync(PacketContext<IPacket> c)
        {
            await gate.Task;
            try
            {
                observed.TrySetResult(c.Connection);
            }
            catch (Exception ex)
            {
                observed.TrySetResult(ex);
            }

            return null;
        }

        PacketHandler<IPacket> cheap = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => new ValueTask<object?>((object?)null));

        FakeConnection connA = new();
        FakeConnection connB = new();
        try
        {
            Task dispatchA = options.ExecuteResolvedHandlerAsync(
                slow, new TestPacket(), connA, encryptedOnWire: false).AsTask();

            // Another connection dispatches while A's handler is still waiting on the gate.
            await options.ExecuteResolvedHandlerAsync(
                cheap, new TestPacket(), connB, encryptedOnWire: false).AsTask();

            gate.SetResult();
            object? seen = await observed.Task.WaitAsync(deadline);
            await dispatchA.WaitAsync(deadline);

            cancelledBeforeFirstAwait.Should().BeTrue("the timeout must fire during the handler's synchronous part");
            seen.Should().BeSameAs(connA, "a handler that outlived its timeout must still see its own connection");
        }
        finally
        {
            gate.TrySetResult();
            connA.Dispose();
            connB.Dispose();
        }
    }

    /// <summary>
    /// If the handler transitions to completed-success right after <c>ExecuteTerminalHandler</c> checks
    /// <c>IsCompletedSuccessfully</c> and the token is cancelled before <c>AwaitHandlerResultAsync</c> reads
    /// <c>pending.Result</c>, the completed response must still be disposed.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerCompletesRightAsTokenCancels_ReleasesReturnedPacket()
    {
        PacketDispatchOptions<IPacket> options = new();
        DisposeCountingPacket response = new();
        FakeConnection connection = new();
        using CancellationTokenSource cts = new();
        FlippingValueTaskSource source = new(response, cts);

        PacketHandler<IPacket> handler = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => new ValueTask<object?>(source, 0));

        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                handler, new TestPacket(), connection, encryptedOnWire: false, cts.Token).AsTask();

            Func<Task> act = () => dispatch.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await act.Should().ThrowAsync<OperationCanceledException>();

            response.DisposeCount.Should().Be(1, "a fast-path result abandoned on cancellation must not leak");
            connection.FakeTcp.SentMessages.Should().BeEmpty();
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// When <c>SkipOutbound</c> is set (e.g. by middleware or void/Task handler shapes), the dispatcher does
    /// not own outbound packet results and must not dispose a packet returned after cancellation.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenSkipOutboundIsSetAndHandlerReturnsAfterCancellation_DoesNotDisposeReturnedPacket()
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>()
            .WithMiddleware(new SkipOutboundMiddleware());

        TaskCompletionSource<object?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketHandler<IPacket> slow = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => new ValueTask<object?>(result.Task));

        DisposeCountingPacket response = new();
        FakeConnection connection = new();
        using CancellationTokenSource cts = new();
        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                slow, new TestPacket(), connection, encryptedOnWire: false, cts.Token).AsTask();

            await cts.CancelAsync();
            result.SetResult(response);

            Func<Task> act = () => dispatch.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await act.Should().ThrowAsync<OperationCanceledException>();

            response.DisposeCount.Should().Be(0);
            connection.FakeTcp.SentMessages.Should().BeEmpty();
        }
        finally
        {
            result.TrySetResult(null);
            connection.Dispose();
        }
    }

    private sealed class SkipOutboundMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            ((PacketContext<IPacket>)context).SkipOutbound = true;
            return next(context.CancellationToken);
        }
    }

    private sealed class FlippingValueTaskSource(object? result, CancellationTokenSource cts) : IValueTaskSource<object?>
    {
        private int _statusCalls;

        public object? GetResult(short token) => result;

        public ValueTaskSourceStatus GetStatus(short token)
        {
            int call = Interlocked.Increment(ref _statusCalls);
            if (call == 1)
            {
                return ValueTaskSourceStatus.Pending;
            }

            cts.Cancel();
            return ValueTaskSourceStatus.Succeeded;
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
        }
    }

    private sealed class DisposeCountingPacket : IPacket, IDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int Length => 0;
        public PacketHeader Header { get; set; }
        public byte[] Serialize() => [];
        public int Serialize(Span<byte> buffer) => 0;
        public void Dispose() => _ = Interlocked.Increment(ref _disposeCount);
    }
}
