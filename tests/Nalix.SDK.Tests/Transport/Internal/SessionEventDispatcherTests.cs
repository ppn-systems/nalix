// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Nalix.Abstractions;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Tests.Transport.Internal;

public sealed class SessionEventDispatcherTests
{
    [Fact]
    public void RunAsyncHandlers_WithoutDispatcher_AllocatesNothingPerFrame()
    {
        using TcpSession session = new(new TransportOptions());
        SessionEventDispatcher events = new(session);
        using BufferLease lease = BufferLease.CopyFrom(new byte[16]);
        Func<ReadOnlyMemory<byte>, Task> handler = static _ => Task.CompletedTask;
        handler += static _ => Task.CompletedTask;
        EventHandler<IBufferLease> received = static (_, _) => { };

        void Frame()
        {
            events.RaiseWithLease(null, lease);
            events.RunAsyncHandlers(null, lease, null);
            events.RaiseWithLease(received, lease);
            events.RunAsyncHandlers(handler, lease, null);
        }

        for (int i = 0; i < 100; i++)
        {
            Frame();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            Frame();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunAsyncHandlers_WhenTheErrorSubscriberThrows_LeavesTheCallersReference(bool synchronousDispatcher)
    {
        using TcpSession session = new(new TransportOptions { Dispatcher = synchronousDispatcher ? new CallingThreadDispatcher() : null });
        SessionEventDispatcher events = new(session);
        BufferLease lease = BufferLease.CopyFrom(new byte[16]);

        _ = Assert.Throws<InvalidOperationException>(() => events.RunAsyncHandlers(
            static _ => throw new ArgumentException("handler"), lease,
            static (_, _) => throw new InvalidOperationException("error subscriber")));

        Assert.Equal(1, References(lease));
        lease.Dispose();
        Assert.Equal(0, References(lease));
    }

    [Fact]
    public void RaiseWithLease_WhenTheHandlerThrowsInsidePost_LeavesTheCallersReference()
    {
        using TcpSession session = new(new TransportOptions { Dispatcher = new CallingThreadDispatcher() });
        SessionEventDispatcher events = new(session);
        BufferLease lease = BufferLease.CopyFrom(new byte[16]);

        _ = Assert.Throws<InvalidOperationException>(() => events.RaiseWithLease(
            static (_, _) => throw new InvalidOperationException("handler"), lease));

        Assert.Equal(1, References(lease));
        lease.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunAsyncHandlers_WhenTheDispatcherRefusesTheWork_ReleasesTheReferenceTakenForIt(bool asyncHandlers)
    {
        using TcpSession session = new(new TransportOptions { Dispatcher = new RefusingDispatcher() });
        SessionEventDispatcher events = new(session);
        BufferLease lease = BufferLease.CopyFrom(new byte[16]);

        _ = Assert.Throws<NotSupportedException>(() =>
        {
            if (asyncHandlers)
            {
                events.RunAsyncHandlers(static _ => Task.CompletedTask, lease, null);
            }
            else
            {
                events.RaiseWithLease(static (_, _) => { }, lease);
            }
        });

        Assert.Equal(1, References(lease));
        lease.Dispose();
    }

    [Fact]
    public void RunAsyncHandlers_WithSeveralHandlers_CallsThemInOrderOfSubscription()
    {
        using TcpSession session = new(new TransportOptions());
        SessionEventDispatcher events = new(session);
        using BufferLease lease = BufferLease.CopyFrom(new byte[16]);
        List<int> calls = [];
        Func<ReadOnlyMemory<byte>, Task> handler = _ => Add(1);
        handler += _ => Add(2);
        handler += _ => Add(3);

        events.RunAsyncHandlers(handler, lease, null);

        Assert.Equal([1, 2, 3], calls);

        Task Add(int call)
        {
            calls.Add(call);
            return Task.CompletedTask;
        }
    }

    private static int References(BufferLease lease)
        => (int)typeof(BufferLease).GetField("_refCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lease)!;

    private sealed class CallingThreadDispatcher : IThreadDispatcher
    {
        public void Post(Action action) => action();
    }

    private sealed class RefusingDispatcher : IThreadDispatcher
    {
        public void Post(Action action) => throw new NotSupportedException("shutting down");
    }
}
