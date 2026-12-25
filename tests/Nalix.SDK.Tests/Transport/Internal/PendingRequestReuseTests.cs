// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Tests.Transport.Internal;

/// <summary>What began for one use of a pooled request ends with that use, whoever rents the object next.</summary>
[Collection(TestCollections.RealServer)]
public sealed class PendingRequestReuseTests
{
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(30);

    public PendingRequestReuseTests() => PacketRegistry.Build();

    [Fact]
    public async Task Subscribe_WhenTheMessageHandlersWereCapturedForAnEarlierUse_DoesNotReachTheNewUse()
    {
        using RaisableFakeSession session = new();
        session.SetNextPacket(new TimeSync());
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        session.OnMessageReceived += (_, _) => Block(entered, release);

        bool settled = await RentAgainDuringAsync(session, session.RaiseMessage, entered, release);

        Assert.False(settled);
    }

    [Fact]
    public async Task Subscribe_WhenTheDisconnectHandlersWereCapturedForAnEarlierUse_DoesNotFaultTheNewUse()
    {
        using RaisableFakeSession session = new();
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        session.OnDisconnected += (_, _) => Block(entered, release);

        bool settled = await RentAgainDuringAsync(session, () => session.RaiseDisconnect(new IOException("gone")), entered, release);

        Assert.False(settled);
    }

    [Fact]
    public async Task ArmTimer_WithTheDeadlineOfAnEarlierUse_KeepsTheDeadlineOfTheCurrentUse()
    {
        using RaisableFakeSession session = new();
        MethodInfo? armTimer = typeof(PendingRequest<TimeSync>).GetMethod("ArmTimer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(armTimer);
        PendingRequest<TimeSync> request = PendingRequest<TimeSync>.Rent(session, static _ => false);
        request.Subscribe();
        ValueTask<TimeSync> task = request.WaitAsync(200, CancellationToken.None);

        _ = armTimer.Invoke(request, [System.Environment.TickCount64 + 600_000]);

        _ = await Assert.ThrowsAsync<TimeoutException>(async () => await task.AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(task.IsFaulted, "The request itself has to time out, not the wait for it.");
        request.Return(wasAwaited: true);
    }

    [Fact]
    public async Task Rent_WhileFramesAndDisconnectsOfTwoSessionsArrive_EndsEachRequestOnceWithItsOwnOutcome()
    {
        using DiagnosticCapture capture = new(DiagnosticsEvents.Requests.InboundFrameFailed);
        using CancellationTokenSource stop = new();
        using DirectDispatchSession first = new();
        using DirectDispatchSession second = new();
        ConcurrentQueue<string> wrong = new();
        Side[] sides = [new(first, 1), new(second, 2)];
        int requests = 0;

        // The servers never pause, so they get threads of their own: on the pool they would starve the requests.
        Task[] servers = [.. sides.SelectMany(side => new[]
        {
            Until(stop.Token, side.RaiseReply),
            Until(stop.Token, side.RaiseRefusal),
            Until(stop.Token, side.RaiseDisconnect),
        })];
        long end = System.Environment.TickCount64 + 3_000;
        Task[] workers = [.. Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            Random random = new(worker);
            while ((System.Environment.TickCount64 < end || Volatile.Read(ref requests) <= 100) && wrong.IsEmpty)
            {
                if (await OneAsync(sides[random.Next(2)], random).ConfigureAwait(false) is { } fault)
                {
                    wrong.Enqueue(fault);
                }

                _ = Interlocked.Increment(ref requests);
            }
        }))];

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(60));
        await stop.CancelAsync();
        await Task.WhenAll(servers).WaitAsync(s_deadline); // a request settled twice throws into the thread that did it

        Assert.Empty(wrong);
        Assert.Empty(capture.Events);
        Assert.True(requests > 100, $"Only {requests} requests ran.");
    }

    // One request: it ends with a reply, a refusal or a disconnect of its own session, by cancellation, or unawaited.
    private static async Task<string?> OneAsync(Side side, Random random)
    {
        using CancellationTokenSource cts = new();
        PendingRequest<TimeSync> request = PendingRequest<TimeSync>.Rent(
            side.Session, static _ => true, rejectSequenceId: random.Next(2) == 0 ? side.Number : (ushort)0);
        request.Subscribe();
        int kind = random.Next(4);
        if (kind == 0)
        {
            Thread.SpinWait(random.Next(200));
            request.Return(wasAwaited: false);
            return null;
        }

        try
        {
            ValueTask<TimeSync> task = request.WaitAsync((int)s_deadline.TotalMilliseconds, cts.Token);
            if (kind == 1)
            {
                Thread.SpinWait(random.Next(200));
                await cts.CancelAsync().ConfigureAwait(false);
            }

            using TimeSync reply = await task.ConfigureAwait(false);
            return reply.Header.SequenceId == side.Number ? null : "a reply of the other session";
        }
        catch (OperationCanceledException) when (kind == 1)
        {
            return null;
        }
        catch (RequestRejectedException refusal)
        {
            return refusal.SequenceId == side.Number ? null : "a refusal of the other session";
        }
        catch (NetworkException error)
        {
            return ReferenceEquals(error.InnerException, side.Dropped) ? null : "a disconnect of the other session";
        }
        catch (TimeoutException)
        {
            return "left waiting";
        }
        finally
        {
            request.Return(wasAwaited: true);
        }
    }

    private static Task Until(CancellationToken stop, Action raise)
        => Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    raise();
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Rents one request, raises the event, and while an earlier handler holds it ends that request and rents it again.
    private static async Task<bool> RentAgainDuringAsync(
        RaisableFakeSession session, Action raise, ManualResetEventSlim entered, ManualResetEventSlim release)
    {
        PendingRequest<TimeSync> reused = PendingRequest<TimeSync>.Rent(session, static _ => true);
        reused.Subscribe();
        ValueTask<TimeSync> cancelled = reused.WaitAsync(0, CancellationToken.None);

        Task raised = Task.Run(raise);
        Assert.True(entered.Wait(s_deadline));
        ValueTask<TimeSync> next = await PendingRequestTableTests.CancelAndRentAgainAsync(session, reused, cancelled);
        release.Set();
        await raised.WaitAsync(s_deadline);

        bool settled = next.IsCompleted;
        reused.Return(wasAwaited: false);
        return settled;
    }

    private static void Block(ManualResetEventSlim entered, ManualResetEventSlim release)
    {
        entered.Set();
        _ = release.Wait(s_deadline);
    }

    /// <summary>One session and what arrives on it, all of it marked with the number of the session.</summary>
    private sealed class Side
    {
        private readonly byte[] _reply;
        private readonly byte[] _refusal;

        public Side(DirectDispatchSession session, ushort number)
        {
            this.Session = session;
            this.Number = number;
            this.Dropped = new IOException($"dropped {number}");

            using TimeSync reply = new();
            reply.Initialize(ControlType.PONG, number);
            _reply = reply.Serialize();
            using Directive refusal = new();
            refusal.Initialize(ControlType.FAIL, ProtocolReason.RATE_LIMITED, ProtocolAdvice.RETRY, number);
            _refusal = refusal.Serialize();
        }

        public DirectDispatchSession Session { get; }

        public ushort Number { get; }

        public IOException Dropped { get; }

        public void RaiseReply() => this.Raise(_reply);

        public void RaiseRefusal() => this.Raise(_refusal);

        public void RaiseDisconnect() => this.Session.DispatchPendingDisconnect(this.Dropped);

        private void Raise(byte[] frame)
        {
            using BufferLease lease = BufferLease.CopyFrom(frame);
            this.Session.DispatchPendingMessage(lease);
        }
    }
}
