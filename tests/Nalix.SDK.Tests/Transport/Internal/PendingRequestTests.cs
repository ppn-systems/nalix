// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Reflection;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Tests.Transport.Internal;

[Collection(TestCollections.RealServer)]
public sealed class PendingRequestTests
{
    [Fact]
    public async Task OnMessageReceived_WhenRequestIsReturnedAndRerentedDuringPredicate_DoesNotCompleteNewRequest()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();

        using BufferLease lease = BufferLease.CopyFrom(new Control().Serialize());
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        using CancellationTokenSource cts = new();

        PendingRequest<Control> a = PendingRequest<Control>.Rent(session, _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return true;
        });
        a.Subscribe();
        ValueTask<Control> aTask = a.WaitAsync(0, cts.Token);

        // The session has snapshotted A and is now inside A's predicate, outside any lock.
        Task deliver = Task.Run(() => a.OnMessageReceived(lease));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        // A is canceled and returned to the pool, then immediately re-rented as B (same pooled instance).
        await cts.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await aTask);
        a.Return(wasAwaited: true);

        // The pool is shared across the process and FIFO, so rent until A comes back.
        List<PendingRequest<Control>> others = [];
        PendingRequest<Control> b = PendingRequest<Control>.Rent(session, _ => false);
        while (!ReferenceEquals(a, b) && others.Count < 10_000)
        {
            others.Add(b);
            b = PendingRequest<Control>.Rent(session, _ => false);
        }

        others.ForEach(static other => other.Return(wasAwaited: false));
        b.Subscribe();
        ValueTask<Control> bTask = b.WaitAsync(0, CancellationToken.None);

        release.Set();
        await deliver;

        bool completedWithStaleFrame = bTask.IsCompleted;
        if (completedWithStaleFrame)
        {
            (await bTask).Dispose();
        }

        b.Return(wasAwaited: completedWithStaleFrame);

        Assert.False(completedWithStaleFrame, "A's frame was delivered to the request that re-rented the pooled instance.");
        Assert.Same(a, b);
    }

    [Theory]
    // expected-SequenceId prefilter on, frames deserialized for 16 same-opcode pending requests
    [InlineData(true, 1)]
    [InlineData(false, 16)]
    public async Task OnMessageReceived_WithManySameOpcodeRequests_DeserializesOnlyForTheMatchingSequenceId(bool prefilter, int expectedDeserializations)
    {
        // Directive, not Control: PendingRequest<T> pools per T, and the other tests here assume Control's pool is untouched.
        const int count = 16;
        const ushort target = 7;

        using RaisableFakeSession session = new();
        session.EnsureRegistry();

        byte[] frame = new Directive().Serialize();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
            frame.AsSpan((int)Nalix.Abstractions.Networking.Packets.PacketHeaderOffset.SequenceId), target);
        using BufferLease lease = BufferLease.CopyFrom(frame);

        // The predicate runs only after a frame was deserialized, so its call count is the deserialization count.
        int deserializations = 0;
        PendingRequest<Directive>[] pending = new PendingRequest<Directive>[count];
        ValueTask<Directive>[] tasks = new ValueTask<Directive>[count];
        for (int i = 0; i < count; i++)
        {
            ushort seq = (ushort)(i + 1);
            pending[i] = prefilter
                ? PendingRequest<Directive>.Rent(session, c => { _ = Interlocked.Increment(ref deserializations); return true; }, seq)
                : PendingRequest<Directive>.Rent(session, c => { _ = Interlocked.Increment(ref deserializations); return c.Header.SequenceId == seq; });
            pending[i].Subscribe();
            tasks[i] = pending[i].WaitAsync(0, CancellationToken.None);
        }

        // What TransportSession.DispatchPendingMessage does: hand the frame to every pending request of the opcode.
        for (int i = 0; i < count; i++)
        {
            pending[i].OnMessageReceived(lease);
        }

        Assert.Equal(expectedDeserializations, deserializations);
        for (int i = 0; i < count; i++)
        {
            bool shouldComplete = i + 1 == target;
            Assert.Equal(shouldComplete, tasks[i].IsCompleted);
            if (shouldComplete)
            {
                using Directive reply = await tasks[i];
                Assert.Equal(target, reply.Header.SequenceId);
            }

            pending[i].Return(wasAwaited: shouldComplete);
        }
    }

    [Fact]
    public void OnMessageReceived_WithCorruptFrameOfTheExpectedOpcode_ReportsAndKeepsWaiting()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();
        using DiagnosticCapture capture = new(DiagnosticsEvents.Requests.InboundFrameFailed);

        // The header carries the expected opcode but the body is cut short, so deserialization fails.
        byte[] frame = new TimeSync().Serialize();
        using BufferLease lease = BufferLease.CopyFrom(frame.AsSpan(0, Nalix.Abstractions.Networking.Packets.PacketConstants.HeaderSize + 1));

        PendingRequest<TimeSync> request = PendingRequest<TimeSync>.Rent(session, _ => true);
        request.Subscribe();
        ValueTask<TimeSync> task = request.WaitAsync(0, CancellationToken.None);

        request.OnMessageReceived(lease);

        Assert.False(task.IsCompleted);
        Assert.Contains(capture.Events, e => e.Log.Tag == "SDK.PendingRequest:OnMessageReceived");
        request.Return(wasAwaited: false);
    }

    [Fact]
    public async Task OnTimeout_WhenTimerFiresBeforeDeadline_StillTimesOutAtDeadline()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();

        PendingRequest<Control> request = PendingRequest<Control>.Rent(session, _ => false);
        request.Subscribe();
        ValueTask<Control> task = request.WaitAsync(300, CancellationToken.None);

        // Simulate a timer that fires early relative to our clock (coarse timer granularity).
        typeof(PendingRequest<Control>).GetMethod("OnTimeout", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(request, null);

        Assert.False(task.IsCompleted);

        TimeoutException ex = await Assert.ThrowsAsync<TimeoutException>(async () => await task.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("within 300 ms", ex.Message, StringComparison.Ordinal);
        request.Return(wasAwaited: true);
    }

    [Fact]
    public async Task OnTimeout_WhenTheRequestIsSettledButNotYetReturned_LeavesItsOutcome()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();
        using BufferLease lease = BufferLease.CopyFrom(new Control().Serialize());
        MethodInfo onTimeout = typeof(PendingRequest<Control>).GetMethod("OnTimeout", BindingFlags.Instance | BindingFlags.NonPublic)!;

        PendingRequest<Control> request = PendingRequest<Control>.Rent(session, static _ => true);
        request.Subscribe();
        long deadline = System.Environment.TickCount64 + 250;
        ValueTask<Control> task = request.WaitAsync(200, CancellationToken.None); // long enough for the reply to win
        request.OnMessageReceived(lease);
        Assert.True(task.IsCompletedSuccessfully);

        // The reply leaves the timer armed until Return, so its callback can run after the deadline.
        Assert.True(SpinWait.SpinUntil(() => System.Environment.TickCount64 > deadline, TimeSpan.FromSeconds(5)));
        _ = onTimeout.Invoke(request, null);

        using Control reply = await task;
        Assert.NotNull(reply);
        request.Return(wasAwaited: true);
    }

    [Fact]
    public void Settle_ForAPreviousUseOfThePooledInstance_DoesNotSettleTheCurrentUse()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();
        MethodInfo trySettle = typeof(PendingRequest<Control>).GetMethod("TrySettle", BindingFlags.Instance | BindingFlags.NonPublic)!;
        PropertyInfo currentUse = typeof(PendingRequest<Control>).GetProperty("CurrentUse", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // A timer or frame callback that began for request A remembers A's use...
        PendingRequest<Control> a = PendingRequest<Control>.Rent(session, _ => true);
        int useOfA = (int)currentUse.GetValue(a)!;
        a.Return(wasAwaited: false);

        // ...and the pool hands the same instance to B before that callback settles anything. The pool is shared
        // and FIFO, so rent until A comes back.
        List<PendingRequest<Control>> others = [];
        PendingRequest<Control> b = PendingRequest<Control>.Rent(session, _ => false);
        while (!ReferenceEquals(a, b) && others.Count < 10_000)
        {
            others.Add(b);
            b = PendingRequest<Control>.Rent(session, _ => false);
        }

        others.ForEach(static other => other.Return(wasAwaited: false));
        Assert.Same(a, b);
        b.Subscribe();
        ValueTask<Control> bTask = b.WaitAsync(0, CancellationToken.None);

        Assert.False((bool)trySettle.Invoke(b, [useOfA])!);
        Assert.False(bTask.IsCompleted);

        // B's own use still settles normally.
        Assert.True((bool)trySettle.Invoke(b, [(int)currentUse.GetValue(b)!])!);
        b.Return(wasAwaited: false);
    }

    [Fact]
    public async Task OnTimeout_WhenTimerFiresAfterReturnAndRerent_DoesNotTimeOutNewRequest()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();

        using BufferLease lease = BufferLease.CopyFrom(new Control().Serialize());

        int bogus = 0;
        for (int i = 0; i < 10_000; i++)
        {
            PendingRequest<Control> a = PendingRequest<Control>.Rent(session, _ => true);
            a.Subscribe();
            ValueTask<Control> aTask = a.WaitAsync(1, CancellationToken.None);

            // Reply right around the 1 ms timer boundary so the timer callback is queued while the reply completes A.
            long target = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * (700 + ((i % 8) * 100)) / 1_000_000);
            while (Stopwatch.GetTimestamp() < target)
            {
                Thread.SpinWait(20);
            }

            a.OnMessageReceived(lease);

            try
            {
                (await aTask).Dispose();
            }
            catch (TimeoutException)
            {
            }

            a.Return(wasAwaited: true);

            PendingRequest<Control> b = PendingRequest<Control>.Rent(session, _ => false);
            b.Subscribe();
            ValueTask<Control> bTask = b.WaitAsync(0, CancellationToken.None); // no timeout: must never complete by itself

            long settle = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 5000);
            while (Stopwatch.GetTimestamp() < settle)
            {
                Thread.SpinWait(20);
            }

            bool bogusTimeout = bTask.IsCompleted;
            if (bogusTimeout)
            {
                bogus++;
            }

            b.Return(wasAwaited: bogusTimeout);
        }

        Assert.Equal(0, bogus);
    }

    [Fact]
    public async Task OnMessageReceived_WhenConcurrentReturnNullsPredicate_DoesNotThrowNullReferenceException()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();

        using BufferLease lease = BufferLease.CopyFrom(new Control().Serialize());

        for (int i = 0; i < 200; i++)
        {
            PendingRequest<Control> req = PendingRequest<Control>.Rent(session, _ => false);
            req.Subscribe();
            ValueTask<Control> waitTask = req.WaitAsync(0, CancellationToken.None);

            using ManualResetEventSlim go = new(false);
            Exception? observed = null;

            Task tDeliver = Task.Run(() =>
            {
                go.Wait();
                try
                {
                    req.OnMessageReceived(lease);
                }
                catch (Exception ex)
                {
                    observed = ex;
                }
            });

            Task tReturn = Task.Run(() =>
            {
                go.Wait();
                req.Return(wasAwaited: false);
            });

            go.Set();
            await Task.WhenAll(tDeliver, tReturn);
            Assert.Null(observed);
            _ = waitTask;
        }
    }

    [Fact]
    public async Task Return_WhenAnotherThreadIsStillSettling_DoesNotCompleteNextRental()
    {
        using GatedUnsubscribeSession session = new();
        session.EnsureRegistry();

        PendingRequest<Control> a = PendingRequest<Control>.Rent(session, _ => true);
        a.Subscribe();

        // A frame wins the settle, then pauses at the end of Unsubscribe before it completes the source.
        session.ArmRemoveGate();
        Task deliver = Task.Run(session.RaiseMessage);
        Assert.True(session.RemoveEntered.Wait(TimeSpan.FromSeconds(5)));

        // Meanwhile the caller's send fails, so it gives the request back without awaiting it.
        a.TrySetException(new InvalidOperationException("send failed"));
        a.Return(wasAwaited: false);

        session.ReleaseRemove();
        await deliver.WaitAsync(TimeSpan.FromSeconds(5));

        // If the instance went back to the pool, the late completion must not reach whoever rents it next.
        List<PendingRequest<Control>> others = [];
        PendingRequest<Control> b = PendingRequest<Control>.Rent(session, _ => false);
        while (!ReferenceEquals(a, b) && others.Count < 10_000)
        {
            others.Add(b);
            b = PendingRequest<Control>.Rent(session, _ => false);
        }

        others.ForEach(static other => other.Return(wasAwaited: false));

        bool completedWithStaleResult = false;
        if (ReferenceEquals(a, b))
        {
            b.Subscribe();
            ValueTask<Control> bTask = b.WaitAsync(0, CancellationToken.None);
            completedWithStaleResult = bTask.IsCompleted;
            if (completedWithStaleResult)
            {
                (await bTask).Dispose();
            }

            b.Return(wasAwaited: completedWithStaleResult);
        }
        else
        {
            b.Return(wasAwaited: false);
        }

        Assert.False(completedWithStaleResult, "A late completion from the returned use reached the next rental of the pooled instance.");
    }

    /// <summary>A fake session whose disconnect-handler removal can be held open to pause a settling thread.</summary>
    private sealed class GatedUnsubscribeSession : TransportSession
    {
        private readonly ManualResetEventSlim _release = new(false);
        private EventHandler<IBufferLease>? _onMessage;
        private EventHandler<Exception>? _onDisconnected;
        private int _armed;

        public ManualResetEventSlim RemoveEntered { get; } = new(false);

        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnDisconnected
        {
            add => _onDisconnected += value;
            remove
            {
                // The last step a settling request takes before it completes its source.
                if (Interlocked.Exchange(ref _armed, 0) == 1)
                {
                    this.RemoveEntered.Set();
                    _ = _release.Wait(TimeSpan.FromSeconds(10));
                }

                _onDisconnected -= value;
            }
        }

        public override event EventHandler<IBufferLease>? OnMessageReceived
        {
            add => _onMessage += value;
            remove => _onMessage -= value;
        }

        public override event EventHandler<Exception>? OnError
        {
            add { }
            remove { }
        }

        public void ArmRemoveGate() => Volatile.Write(ref _armed, 1);

        public void ReleaseRemove() => _release.Set();

        public void EnsureRegistry() => PacketRegistry.Build();

        public void RaiseMessage()
        {
            using BufferLease lease = BufferLease.CopyFrom(new Control().Serialize());
            _onMessage?.Invoke(this, lease);
        }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync()
        {
            _onDisconnected?.Invoke(this, new InvalidOperationException("disconnect"));
            return Task.CompletedTask;
        }

        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _release.Dispose();
                this.RemoveEntered.Dispose();
            }
        }
    }
}
