// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.IO;
using System.Reflection;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Tests.Transport.Internal;

[Collection(TestCollections.RealServer)]
public sealed class PendingRequestTableTests
{
    public PendingRequestTableTests() => PacketRegistry.Build();

    [Fact]
    public async Task DispatchMessage_WhenARequestIsRentedAgainWhileAnEarlierOneRuns_DoesNotReachTheNewUse()
    {
        using DirectDispatchSession session = new();
        using TimeSync packet = new(); // a whole packet, so the predicate runs
        using BufferLease reply = BufferLease.CopyFrom(packet.Serialize());
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        PendingRequest<TimeSync> blocking = PendingRequest<TimeSync>.Rent(session, reply =>
        {
            entered.Set();
            _ = release.Wait(TimeSpan.FromSeconds(10));
            return false;
        });
        PendingRequest<TimeSync> reused = PendingRequest<TimeSync>.Rent(session, static _ => true);
        blocking.Subscribe();
        reused.Subscribe();
        ValueTask<TimeSync> cancelled = reused.WaitAsync(0, CancellationToken.None);

        Task deliver = Task.Run(() => session.DispatchPendingMessage(reply));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        ValueTask<TimeSync> next = await CancelAndRentAgainAsync(session, reused, cancelled);
        release.Set();
        await deliver.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(next.IsCompleted);
        reused.Return(wasAwaited: false);
        blocking.Return(wasAwaited: false);
    }

    [Fact]
    public async Task DispatchDisconnect_WhenARequestIsRentedAgainWhileAnEarlierOneRuns_DoesNotFaultTheNewUse()
    {
        using DirectDispatchSession session = new();
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        using DisconnectWatch blocking = new(session, error =>
        {
            entered.Set();
            _ = release.Wait(TimeSpan.FromSeconds(10));
        });
        PendingRequest<TimeSync> reused = PendingRequest<TimeSync>.Rent(session, static _ => true);
        reused.Subscribe();
        ValueTask<TimeSync> cancelled = reused.WaitAsync(0, CancellationToken.None);

        Task drop = Task.Run(() => session.DispatchPendingDisconnect(new IOException("gone")));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        ValueTask<TimeSync> next = await CancelAndRentAgainAsync(session, reused, cancelled);
        release.Set();
        await drop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(next.IsCompleted);
        Assert.Equal(1, Count(session.PendingRequests));
        reused.Return(wasAwaited: false);
    }

    [Fact]
    public async Task DispatchMessage_WhenARequestIsRentedAgainWhileADirectiveIsDelivered_DoesNotRejectTheNewUse()
    {
        const ushort sequenceId = 7;
        using DirectDispatchSession session = new();
        using Directive directive = new();
        directive.Initialize(ControlType.FAIL, ProtocolReason.RATE_LIMITED, ProtocolAdvice.RETRY, sequenceId);
        using BufferLease frame = BufferLease.CopyFrom(directive.Serialize());
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        PendingRequest<Directive> blocking = PendingRequest<Directive>.Rent(session, reply =>
        {
            entered.Set();
            _ = release.Wait(TimeSpan.FromSeconds(10));
            return false;
        });
        PendingRequest<TimeSync> reused = PendingRequest<TimeSync>.Rent(session, static _ => true, rejectSequenceId: sequenceId);
        blocking.Subscribe();
        reused.Subscribe();
        ValueTask<TimeSync> cancelled = reused.WaitAsync(0, CancellationToken.None);

        Task deliver = Task.Run(() => session.DispatchPendingMessage(frame));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        ValueTask<TimeSync> next = await CancelAndRentAgainAsync(session, reused, cancelled, sequenceId);
        release.Set();
        await deliver.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(next.IsCompleted);
        reused.Return(wasAwaited: false);
        blocking.Return(wasAwaited: false);
    }

    // Cancels the current use of the instance, gives it back and rents it for a new request that is left waiting.
    internal static async Task<ValueTask<TimeSync>> CancelAndRentAgainAsync(
        TransportSession session, PendingRequest<TimeSync> request, ValueTask<TimeSync> waiting, ushort rejectSequenceId = 0)
    {
        request.TrySetException(new OperationCanceledException());
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        request.Return(wasAwaited: true);

        // The pool is shared and FIFO, so rent until the instance comes back.
        List<PendingRequest<TimeSync>> others = [];
        PendingRequest<TimeSync> again = Rent();
        while (!ReferenceEquals(request, again) && others.Count < 10_000)
        {
            others.Add(again);
            again = Rent();
        }

        others.ForEach(static other => other.Return(wasAwaited: false));
        Assert.Same(request, again);
        again.Subscribe();
        return again.WaitAsync(0, CancellationToken.None);

        PendingRequest<TimeSync> Rent() => PendingRequest<TimeSync>.Rent(session, static _ => true, rejectSequenceId: rejectSequenceId);
    }

    private static int Count(PendingRequestTable table)
        => (int)typeof(PendingRequestTable).GetField("_count", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!;
}
