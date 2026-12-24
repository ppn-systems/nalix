// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Tests.Transport.Internal;

[Collection(TestCollections.RealServer)]
public sealed class PendingRequestTableTests
{
    public PendingRequestTableTests() => PacketRegistry.Build();

    [Fact]
    public void DispatchMessage_WhenObserversWaitForOtherNumbers_CallsOnlyThoseThatMayWantTheFrame()
    {
        PendingRequestTable table = new();
        Recorder numberOne = new(TimeSync.StaticOpCode, expected: 1);
        Recorder numberTwo = new(TimeSync.StaticOpCode, expected: 2);
        Recorder byPredicate = new(TimeSync.StaticOpCode);
        Recorder rejectedByOne = new(Control.StaticOpCode, expected: 9, reject: 1);
        Recorder otherOpCode = new(Control.StaticOpCode);
        Recorder[] all = [numberOne, numberTwo, byPredicate, rejectedByOne, otherOpCode];
        Array.ForEach(all, table.Register);

        using BufferLease reply = Frame(TimeSync.StaticOpCode, 1);
        table.DispatchMessage(reply);

        Assert.Equal([1, 0, 1, 0, 0], all.Select(static r => r.Frames));

        using BufferLease directive = Frame(Directive.StaticOpCode, 1);
        table.DispatchMessage(directive);
        using BufferLease otherDirective = Frame(Directive.StaticOpCode, 2);
        table.DispatchMessage(otherDirective);

        Assert.Equal([1, 0, 1, 1, 0], all.Select(static r => r.Frames));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(40)]
    public void DispatchMessage_WithSeveralObserversOfOneNumber_HandsEachTheFrame(int count)
    {
        PendingRequestTable table = new();
        Recorder[] all = [.. Enumerable.Range(0, count).Select(static _ => new Recorder(TimeSync.StaticOpCode, expected: 5))];
        Array.ForEach(all, table.Register);

        using BufferLease reply = Frame(TimeSync.StaticOpCode, 5);
        table.DispatchMessage(reply);

        Assert.All(all, static r => Assert.Equal(1, r.Frames));
    }

    [Fact]
    public void Unregister_WhenAnotherObserverTookTheSlot_KeepsTheOther()
    {
        PendingRequestTable table = new();
        Recorder first = new(TimeSync.StaticOpCode);
        Recorder second = new(TimeSync.StaticOpCode);
        table.Register(first);
        table.DispatchDisconnect(new IOException("gone"));
        table.Register(second);

        table.Unregister(first);
        using BufferLease reply = Frame(TimeSync.StaticOpCode, 1);
        table.DispatchMessage(reply);

        Assert.Equal(first.Slot, second.Slot);
        Assert.Equal(1, second.Frames);
        Assert.Equal(1, first.Disconnects);
    }

    [Fact]
    public void Register_AfterSlotsAreFreed_HoldsEveryObserverOnce()
    {
        PendingRequestTable table = new();
        Recorder[] all = [.. Enumerable.Range(0, 100).Select(static _ => new Recorder(TimeSync.StaticOpCode))];
        Array.ForEach(all, table.Register);
        for (int i = 0; i < all.Length; i += 2)
        {
            table.Unregister(all[i]);
        }

        for (int i = 0; i < all.Length; i += 2)
        {
            table.Register(all[i]);
        }

        using BufferLease reply = Frame(TimeSync.StaticOpCode, 1);
        table.DispatchMessage(reply);
        table.DispatchDisconnect(new IOException("gone"));

        Assert.All(all, static r => Assert.Equal((1, 1), (r.Frames, r.Disconnects)));
        Assert.Equal(100, all.Select(static r => r.Slot).Distinct().Count());
        Assert.Equal(0, Count(table));
    }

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

    // Cancels the current use of the instance, gives it back and rents it for a new request that is left waiting.
    private static async Task<ValueTask<TimeSync>> CancelAndRentAgainAsync(
        DirectDispatchSession session, PendingRequest<TimeSync> request, ValueTask<TimeSync> waiting)
    {
        request.TrySetException(new OperationCanceledException());
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        request.Return(wasAwaited: true);

        // The pool is shared and FIFO, so rent until the instance comes back.
        List<PendingRequest<TimeSync>> others = [];
        PendingRequest<TimeSync> again = PendingRequest<TimeSync>.Rent(session, static _ => true);
        while (!ReferenceEquals(request, again) && others.Count < 10_000)
        {
            others.Add(again);
            again = PendingRequest<TimeSync>.Rent(session, static _ => true);
        }

        others.ForEach(static other => other.Return(wasAwaited: false));
        Assert.Same(request, again);
        again.Subscribe();
        return again.WaitAsync(0, CancellationToken.None);
    }

    internal static int Count(PendingRequestTable table)
        => (int)typeof(PendingRequestTable).GetField("_count", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!;

    private static BufferLease Frame(ushort opCode, ushort sequenceId)
    {
        byte[] frame = new byte[PacketConstants.HeaderSize];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, opCode);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan((int)PacketHeaderOffset.SequenceId), sequenceId);
        return BufferLease.CopyFrom(frame);
    }

    private sealed class Recorder(ushort opCode, ushort expected = 0, ushort reject = 0) : IPendingRequestObserver
    {
        public int Frames { get; private set; }

        public int Disconnects { get; private set; }

        public int Slot { get; set; }

        public int CurrentUse => 0;

        public ushort OpCode => opCode;

        public ushort ExpectedSequenceId => expected;

        public ushort RejectSequenceId => reject;

        public void OnMessageReceived([Borrowed] IBufferLease buffer, int use) => this.Frames++;

        public void OnDisconnected(Exception error, int use) => this.Disconnects++;
    }
}
