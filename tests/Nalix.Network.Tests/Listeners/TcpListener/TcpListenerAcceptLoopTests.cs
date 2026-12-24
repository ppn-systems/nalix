// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Network.Internal;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Listeners.Tcp;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

/// <summary>
/// Regression tests for the 2026-07-28 prod incident: a transient ListenerClosed/SocketAborted
/// accept result (no real cancellation) used to permanently break AcceptConnectionsAsync, killing
/// the only accept-worker (MaxParallel defaulted to 1) while the process stayed alive.
/// </summary>
public sealed class TcpListenerAcceptLoopTests
{
    private sealed class StubTcpListener : TcpListenerBase
    {
        // The port is never bound here; it only tells the events of one test from those of another.
        public StubTcpListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard, ushort port = 12348)
            : base(port, protocol, hub, guard)
        {
        }

        /// <summary>When set, every accepted socket is closed and reported as <c>Failed</c>.</summary>
        public Action? OnSetUpFailed { get; set; }

        /// <summary>Errors the next accept calls report, one per call, before the real socket is asked.</summary>
        public ConcurrentQueue<SocketError> AcceptErrors { get; } = new();

        /// <summary>Runs when an accept call reports one of <see cref="AcceptErrors"/>.</summary>
        public Action? OnAcceptError { get; set; }

        internal override ValueTask<Socket> BeginAcceptAsync(PooledAcceptContext context, Socket listener, CancellationToken cancellationToken)
        {
            if (!this.AcceptErrors.TryDequeue(out SocketError error))
            {
                return base.BeginAcceptAsync(context, listener, cancellationToken);
            }

            this.OnAcceptError?.Invoke();
            return ValueTask.FromException<Socket>(new SocketException((int)error));
        }

        internal override AcceptResult ProcessAcceptedSocket(Socket socket, PooledAcceptContext context)
        {
            if (this.OnSetUpFailed is null)
            {
                return base.ProcessAcceptedSocket(socket, context);
            }

            socket.Dispose();
            this.OnSetUpFailed();
            return new AcceptResult(AcceptConnectionResult.Failed, null);
        }

        public Task HandleAcceptFailure(ErrorBackoff backoff, Exception error, CancellationToken token) =>
            (Task)typeof(TcpListenerBase).GetMethod("HandleAcceptFailureAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(this, [backoff, error, token])!;

        public Task RunAcceptLoop(IWorkerContext ctx, CancellationToken token) => AcceptConnectionsAsync(ctx, token);

        public void KillListenerSocket() =>
            typeof(TcpListenerBase).GetField("_listener", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(this, null);

        public void UseListenerSocket(Socket socket) =>
            typeof(TcpListenerBase).GetField("_listener", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(this, socket);

        // The accept loop only backs off while the listener reports RUNNING.
        public void MarkRunning() =>
            typeof(TcpListenerBase).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(this, 2);
    }

    private sealed class CountingWorkerContext(CancellationToken token) : IWorkerContext
    {
        public int BeatCount;

        public ISnowflake Id => null!;
        public string Name => "test";
        public string Group => "test";
        public bool IsCancellationRequested => token.IsCancellationRequested;

        public void Beat() => Interlocked.Increment(ref BeatCount);
        public void Advance(long delta, string? note = null) { }
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenListenerSocketClosed_RetriesInsteadOfBreaking()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        using StubTcpListener listener = new StubTcpListener(protocol, hub, guard);

        // _listener == null -> CreateConnectionAsync returns ListenerClosed on every call,
        // with no cancellation ever requested until we say so below.
        listener.KillListenerSocket();

        using CancellationTokenSource cts = new CancellationTokenSource();
        CountingWorkerContext ctx = new CountingWorkerContext(cts.Token);

        Task loopTask = listener.RunAcceptLoop(ctx, cts.Token);

        // Old (buggy) behavior: loop breaks after the first ListenerClosed -> exactly 1 Beat().
        // Fixed behavior: loop retries every 50ms -> multiple Beats while uncancelled.
        await Task.Delay(220);
        loopTask.IsCompleted.Should().BeFalse("a transient ListenerClosed without cancellation must not break the accept loop");
        Volatile.Read(ref ctx.BeatCount).Should().BeGreaterThan(1, "the loop must retry (heartbeat again) instead of exiting after one transient failure");

        // Now request real shutdown -> loop must still terminate correctly (no regression).
        await cts.CancelAsync();
        Task completed = await Task.WhenAny(loopTask, Task.Delay(TimeSpan.FromSeconds(2)));
        completed.Should().Be(loopTask, "the loop must still exit promptly once cancellation is actually requested");
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenLimiterRejects_KeepsAcceptingWithoutBackoff()
    {
        const int RejectedConnections = 300;

        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        int rejections = 0;
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(call =>
        {
            _ = Interlocked.Increment(ref rejections);
            return false;
        });

        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(RejectedConnections * 2);

        using StubTcpListener listener = new StubTcpListener(protocol, hub, guard);
        listener.UseListenerSocket(acceptor);
        listener.MarkRunning();

        // Queue every connection in the backlog first, so the loop only has to accept and reject them.
        Socket[] clients = new Socket[RejectedConnections];
        try
        {
            for (int i = 0; i < clients.Length; i++)
            {
                clients[i] = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await clients[i].ConnectAsync(acceptor.LocalEndPoint!);
            }

            using CancellationTokenSource cts = new CancellationTokenSource();
            CountingWorkerContext ctx = new CountingWorkerContext(cts.Token);
            Stopwatch elapsed = Stopwatch.StartNew();
            Task loopTask = listener.RunAcceptLoop(ctx, cts.Token);

            while (Volatile.Read(ref rejections) < RejectedConnections && elapsed.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(5);
            }

            elapsed.Stop();
            await cts.CancelAsync();
            acceptor.Close();
            _ = await Task.WhenAny(loopTask, Task.Delay(TimeSpan.FromSeconds(2)));

            // A rejected peer must not stall the accept loop for everyone else: with a pause per rejection,
            // these connections alone would hold it for at least 3 s.
            Volatile.Read(ref rejections).Should().BeGreaterThanOrEqualTo(RejectedConnections);
            elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(2500));
        }
        finally
        {
            foreach (Socket? client in clients)
            {
                client?.Dispose();
            }
        }
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenAcceptKeepsFailingWithSocketError_BacksOffCountsAndReports()
    {
        // Shutting a listening socket down makes every later accept fail on Linux only.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using Socket broken = CreateListeningSocket();
        broken.Shutdown(SocketShutdown.Both);

        await AssertBacksOffCountsAndReports(broken, 12349, "error=InvalidArgument");
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenAcceptKeepsThrowing_BacksOffCountsAndReports()
    {
        // Bound but not listening: the accept call throws InvalidOperationException.
        using Socket broken = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        broken.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        await AssertBacksOffCountsAndReports(broken, 12350, "error=InvalidOperationException");
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenAcceptingWorksAgain_AcceptsAndStartsTheDelayOver()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const ushort Port = 12351;
        using Socket broken = CreateListeningSocket();
        broken.Shutdown(SocketShutdown.Both);
        using Socket healthy = CreateListeningSocket();

        using StubTcpListener listener = CreateListener(Port);
        TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.OnSetUpFailed = () => accepted.TrySetResult();
        listener.UseListenerSocket(broken);
        listener.MarkRunning();

        using EventLog events = new(Port);
        using CancellationTokenSource cts = new();
        Task loopTask = Task.Run(() => listener.RunAcceptLoop(new CountingWorkerContext(cts.Token), cts.Token));
        try
        {
            await WaitUntil(() => listener.Metrics.TotalErrors >= 4);

            listener.UseListenerSocket(healthy);
            using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(healthy.LocalEndPoint!);
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await WaitUntil(() => events.Of(DiagnosticsEvents.Internal.Information).Length == 1);
            events.Of(DiagnosticsEvents.Internal.Information)[0].Should().Contain("accept-recovered").And.Contain("failures=");
            int before = events.Of(DiagnosticsEvents.Internal.LoopFaulted).Length;

            // The pending accept fails now; the failure after a success is the first one again.
            healthy.Shutdown(SocketShutdown.Both);

            await WaitUntil(() => events.Of(DiagnosticsEvents.Internal.LoopFaulted).Length > before);
            events.Of(DiagnosticsEvents.Internal.LoopFaulted)[before].Should().Contain("failures=1 next-delay-ms=10");
        }
        finally
        {
            await cts.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task HandleAcceptFailureAsync_WhenCancelledDuringALongPause_ReturnsAtOnce()
    {
        using StubTcpListener listener = CreateListener(12352);
        ErrorBackoff backoff = new();
        for (int i = 0; i < 200; i++)
        {
            _ = backoff.RecordFailure();
        }

        using CancellationTokenSource cts = new();
        Task pause = listener.HandleAcceptFailure(backoff, new SocketException((int)SocketError.TooManyOpenSockets), cts.Token);
        pause.IsCompleted.Should().BeFalse("after 200 failures the pause is a full second");

        Stopwatch elapsed = Stopwatch.StartNew();
        await cts.CancelAsync();
        await pause.WaitAsync(TimeSpan.FromSeconds(5));

        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenConnectionSetUpFails_KeepsAcceptingWithoutBackoff()
    {
        const int Connections = 300;

        using Socket acceptor = CreateListeningSocket();
        using StubTcpListener listener = CreateListener(12353);
        int failed = 0;
        TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.OnSetUpFailed = () =>
        {
            if (Interlocked.Increment(ref failed) == Connections)
            {
                _ = all.TrySetResult();
            }
        };
        listener.UseListenerSocket(acceptor);
        listener.MarkRunning();

        Socket[] clients = new Socket[Connections];
        try
        {
            for (int i = 0; i < clients.Length; i++)
            {
                clients[i] = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await clients[i].ConnectAsync(acceptor.LocalEndPoint!);
            }

            using CancellationTokenSource cts = new();
            Task loopTask = Task.Run(() => listener.RunAcceptLoop(new CountingWorkerContext(cts.Token), cts.Token));

            // With even the shortest pause per failure, these connections would hold the loop for at least 3 s.
            await all.Task.WaitAsync(TimeSpan.FromMilliseconds(2500));

            await cts.CancelAsync();
            acceptor.Close();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            foreach (Socket? client in clients)
            {
                client?.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.ConnectionAborted)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.NetworkUnreachable)]
    public async Task AcceptConnectionsAsync_WhenErrorIsAboutOneConnection_CountsItAndAcceptsWithoutPause(SocketError error)
    {
        const int Errors = 100;
        ushort port = (ushort)(12400 + (int)error % 100);

        // With the shortest pause per error these would hold the loop for at least 1 s, with a growing one for 50 s.
        (TimeSpan elapsed, long counted, EventLog events) = await AcceptAfterErrors(port, error, Errors);
        using (events)
        {
            elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(900));
            counted.Should().Be(Errors);
            events.Of(DiagnosticsEvents.Internal.LoopFaulted).Should().BeEmpty();
            events.Of(DiagnosticsEvents.Internal.Critical).Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(SocketError.TooManyOpenSockets)]
    [InlineData(SocketError.NetworkDown)]
    public async Task AcceptConnectionsAsync_WhenErrorIsAboutTheListener_PausesAndReports(SocketError error)
    {
        const int Errors = 5;
        ushort port = (ushort)(12500 + (int)error % 100);

        (TimeSpan elapsed, long counted, EventLog events) = await AcceptAfterErrors(port, error, Errors);
        using (events)
        {
            elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90));
            counted.Should().Be(Errors);
            events.Of(DiagnosticsEvents.Internal.LoopFaulted).Should().HaveCount(3)
                  .And.OnlyContain(m => m.Contains($"error={error} "));
        }
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenErrorIsAboutOneConnectionDuringFailures_EndsTheSeries()
    {
        const ushort Port = 12354;
        using Socket acceptor = CreateListeningSocket();
        using StubTcpListener listener = CreateListener(Port);
        listener.UseListenerSocket(acceptor);
        listener.MarkRunning();
        SocketError[] errors =
        [
            SocketError.TooManyOpenSockets, SocketError.TooManyOpenSockets, SocketError.TooManyOpenSockets,
            SocketError.ConnectionReset, SocketError.TooManyOpenSockets
        ];
        foreach (SocketError error in errors)
        {
            listener.AcceptErrors.Enqueue(error);
        }

        using EventLog events = new(Port);
        using CancellationTokenSource cts = new();
        Task loopTask = Task.Run(() => listener.RunAcceptLoop(new CountingWorkerContext(cts.Token), cts.Token));
        try
        {
            await WaitUntil(() => events.Of(DiagnosticsEvents.Internal.LoopFaulted).Length == 3);

            events.Of(DiagnosticsEvents.Internal.LoopFaulted)[2].Should().Contain("failures=1 next-delay-ms=10");
            events.Of(DiagnosticsEvents.Internal.Information).Should().ContainSingle().Which.Should().Contain("failures=3");
        }
        finally
        {
            await cts.CancelAsync();
            acceptor.Close();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task AcceptConnectionsAsync_WhenCancelledAsAConnectionIsAborted_EndsTheLoop()
    {
        using Socket acceptor = CreateListeningSocket();
        using StubTcpListener listener = CreateListener(12355);
        using CancellationTokenSource cts = new();
        listener.UseListenerSocket(acceptor);
        listener.MarkRunning();
        listener.AcceptErrors.Enqueue(SocketError.ConnectionAborted);
        listener.OnAcceptError = cts.Cancel;

        Task loopTask = Task.Run(() => listener.RunAcceptLoop(new CountingWorkerContext(cts.Token), cts.Token));

        await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        listener.Metrics.TotalErrors.Should().Be(1);
    }

    /// <summary>Runs the loop until it accepts a waiting client after <paramref name="count"/> failed calls.</summary>
    private static async Task<(TimeSpan Elapsed, long Counted, EventLog Events)> AcceptAfterErrors(
        ushort port, SocketError error, int count)
    {
        using Socket acceptor = CreateListeningSocket();
        using StubTcpListener listener = CreateListener(port);
        TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.OnSetUpFailed = () => accepted.TrySetResult();
        listener.UseListenerSocket(acceptor);
        listener.MarkRunning();
        for (int i = 0; i < count; i++)
        {
            listener.AcceptErrors.Enqueue(error);
        }

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);

        EventLog events = new(port);
        using CancellationTokenSource cts = new();
        Stopwatch elapsed = Stopwatch.StartNew();
        Task loopTask = Task.Run(() => listener.RunAcceptLoop(new CountingWorkerContext(cts.Token), cts.Token));
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            elapsed.Stop();
        }
        finally
        {
            await cts.CancelAsync();
            acceptor.Close();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        return (elapsed.Elapsed, listener.Metrics.TotalErrors, events);
    }

    private static async Task AssertBacksOffCountsAndReports(Socket broken, ushort port, string error)
    {
        using StubTcpListener listener = CreateListener(port);
        listener.UseListenerSocket(broken);
        listener.MarkRunning();

        using EventLog events = new(port);
        using CancellationTokenSource cts = new();
        Stopwatch elapsed = Stopwatch.StartNew();

        // Task.Run: a loop that never yields must not hang the test itself.
        Task loopTask = Task.Run(() => listener.RunAcceptLoop(new CountingWorkerContext(cts.Token), cts.Token));
        try
        {
            await WaitUntil(() => listener.Metrics.TotalErrors >= 5);
            elapsed.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90));
        }
        finally
        {
            await cts.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        string[] reports = events.Of(DiagnosticsEvents.Internal.LoopFaulted);
        int expected = (int)Math.Log2(listener.Metrics.TotalErrors) + 1;
        reports.Should().HaveCount(expected, "events come at failures 1, 2, 4, 8, …");
        for (int i = 0; i < reports.Length; i++)
        {
            reports[i].Should().Contain(error).And.Contain($"failures={1 << i} ");
        }
    }

    private static Socket CreateListeningSocket()
    {
        Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Listen(600);
        return socket;
    }

    private static StubTcpListener CreateListener(ushort port)
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        return new StubTcpListener(Substitute.For<IProtocol>(), Substitute.For<IConnectionHub>(), guard, port);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the awaited signal must arrive");
            await Task.Delay(5);
        }
    }

    /// <summary>Collects the diagnostic events of the listener on one port.</summary>
    private sealed class EventLog : IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly ConcurrentQueue<(string Name, string Message)> _events = new();
        private readonly string _port;
        private readonly IDisposable _subscription;

        public EventLog(ushort port)
        {
            _port = $"port={port} ";
            _subscription = DiagnosticsEvents.Source.Subscribe(this);
        }

        public string[] Of(string name) => [.. _events.Where(e => e.Name == name).Select(static e => e.Message)];

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog log && log.Message.Contains(_port, StringComparison.Ordinal))
            {
                _events.Enqueue((value.Key, log.Message));
            }
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() => _subscription.Dispose();
    }
}
