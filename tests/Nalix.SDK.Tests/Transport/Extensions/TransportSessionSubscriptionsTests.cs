// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

public sealed class TransportSessionSubscriptionsTests
{
    [Fact]
    public void On_WhenArgumentsAreNull_ThrowsArgumentNullException()
    {
        RaisableFakeSession session = new();

        _ = Assert.Throws<ArgumentNullException>(() => TransportSessionSubscriptions.On<Control>(null!, _ => { }));
        _ = Assert.Throws<ArgumentNullException>(() => session.On<Control>(null!));
    }

    [Fact]
#pragma warning disable CS0618
    public void OnOnce_WhenMultipleMessagesArrive_FiresOnlyOnce()
    {
        RaisableFakeSession session = new();

        if (!PacketRegistry.IsBuilt)
        {
            session.EnsureRegistry();
        }

        int count = 0;
        using IDisposable sub = session.OnOnce<Control>(_ => true, _ => count++);

        session.SetNextPacket(new Control());
        session.RaiseMessage();
        session.SetNextPacket(new Control());
        session.RaiseMessage();

        Assert.Equal(1, count);
    }
#pragma warning restore CS0618

    [Fact]
    public void On_WhenDisposedWhileAFrameWaitsOnTheDispatcher_DoesNotCallTheHandler()
    {
        RaisableFakeSession session = new();
        if (!PacketRegistry.IsBuilt)
        {
            session.EnsureRegistry();
        }

        QueueDispatcher dispatcher = new();
        session.Options.Dispatcher = dispatcher;

        int typed = 0;
        int matched = 0;
        IDisposable typedSub = session.On<Control>(_ => typed++);
        IDisposable predicateSub = session.On(_ => true, _ => matched++);

        session.SetNextPacket(new Control());
        session.RaiseMessage();
        Assert.Equal(1, dispatcher.Count);

        // The application unsubscribes on its dispatcher thread before the queued frame runs there.
        typedSub.Dispose();
        predicateSub.Dispose();
        dispatcher.RunAll();

        Assert.Equal(0, typed);
        Assert.Equal(0, matched);
    }

    [Fact]
#pragma warning disable CS0618
    public void OnOnce_WhenDisposedWhileAFrameWaitsOnTheDispatcher_DoesNotCallTheHandler()
    {
        RaisableFakeSession session = new();
        if (!PacketRegistry.IsBuilt)
        {
            session.EnsureRegistry();
        }

        QueueDispatcher dispatcher = new();
        session.Options.Dispatcher = dispatcher;

        int count = 0;
        IDisposable sub = session.OnOnce<Control>(_ => true, _ => count++);

        session.SetNextPacket(new Control());
        session.RaiseMessage();
        sub.Dispose();
        dispatcher.RunAll();

        Assert.Equal(0, count);
    }
#pragma warning restore CS0618

    [Fact]
#pragma warning disable CS0618
    public void SubscribeTemp_WhenDisposedWhileADisconnectWaitsOnTheDispatcher_DoesNotCallOnDisconnected()
    {
        RaisableFakeSession session = new();
        QueueDispatcher dispatcher = new();
        session.Options.Dispatcher = dispatcher;

        int typed = 0;
        int filtered = 0;
        IDisposable typedSub = session.SubscribeTemp<Control>(_ => { }, _ => typed++);
        IDisposable filteredSub = session.SubscribeTemp<Control>(_ => true, _ => { }, _ => filtered++);

        session.RaiseDisconnect(new InvalidOperationException("disconnect"));
        Assert.Equal(1, dispatcher.Count);

        // The application unsubscribes on its dispatcher thread before the queued disconnect runs there.
        typedSub.Dispose();
        filteredSub.Dispose();
        dispatcher.RunAll();

        Assert.Equal(0, typed);
        Assert.Equal(0, filtered);
    }

    [Fact]
    public void SubscribeTemp_WhenDisconnectedBeforeDispose_CallsOnDisconnected()
    {
        RaisableFakeSession session = new();

        Exception? typed = null;
        Exception? filtered = null;
        using IDisposable typedSub = session.SubscribeTemp<Control>(_ => { }, ex => typed = ex);
        using IDisposable filteredSub = session.SubscribeTemp<Control>(_ => true, _ => { }, ex => filtered = ex);

        InvalidOperationException error = new("disconnect");
        session.RaiseDisconnect(error);

        Assert.Same(error, typed);
        Assert.Same(error, filtered);
    }
#pragma warning restore CS0618

    [Fact]
    public void On_WhenPredicateThrows_DoesNotPropagateToCaller()
    {
        RaisableFakeSession session = new();
        using IDisposable sub = session.On(_ => throw new InvalidOperationException("predicate failed"), _ => { });

        Exception? ex = Record.Exception(session.RaiseMessage);

        Assert.Null(ex);
    }

    /// <summary>Holds posted work until the test runs it, like a UI thread that has not reached its queue yet.</summary>
    private sealed class QueueDispatcher : Nalix.SDK.IThreadDispatcher
    {
        private readonly Queue<Action> _queue = new();

        public int Count => _queue.Count;

        public void Post(Action action) => _queue.Enqueue(action);

        public void RunAll()
        {
            while (_queue.TryDequeue(out Action? action))
            {
                action();
            }
        }
    }
}
