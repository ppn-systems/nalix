// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Moq;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Extensions;

/// <summary>What ends a request that is answered in parts, and where the packets that had arrived go.</summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class HeaderStreamExtensionsPartsTests
{
    private const ushort Sequence = 4200;
    private const int LongTimeoutMs = 60_000;
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);

    public HeaderStreamExtensionsPartsTests()
    {
        PacketRegistry.Build();
        PartLedger.Reset();
    }

    public enum Send
    {
        Fails,
        IsCancelled,
        TimesOut
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task RequestWithStreamAsync_WhenTheServerRefuses_ThrowsAndReleasesWhatArrived(int streams, int arrived, ControlType type)
    {
        PartSession session = new();
        byte[][] answers = [Frame(new PartHeader { Tag = 1 }), Item(2), Item(3)];
        session.Sent = (_, _) =>
        {
            Array.ForEach(answers[..arrived], session.Emit);
            session.Emit(Refusal(Sequence, type));
            return Task.CompletedTask;
        };

        RequestRejectedException refusal = await Assert.ThrowsAsync<RequestRejectedException>(
            () => CallAsync(session, streams).WaitAsync(s_deadline));

        Assert.Equal(ProtocolReason.RATE_LIMITED, refusal.Reason);
        Assert.Equal(Sequence, refusal.SequenceId);
        AssertNothingLeft(session);
    }

    public static TheoryData<int, int, ControlType> Refusals()
    {
        TheoryData<int, int, ControlType> data = [];
        foreach (int streams in new[] { 1, 2, 3 })
        {
            foreach (int arrived in new[] { 0, 1, 3 })
            {
                data.Add(streams, arrived, ControlType.FAIL);
                data.Add(streams, arrived, ControlType.TIMEOUT);
            }
        }

        return data;
    }

    [Theory]
    [InlineData(Sequence + 1, ControlType.FAIL, 0u)]
    [InlineData(Sequence, ControlType.FAIL, 0x1234u)]
    [InlineData(Sequence, ControlType.ERROR, 0u)]
    public async Task RequestWithStreamAsync_WhenADirectiveDoesNotRefuseTheRequest_GoesOn(ushort sequenceId, ControlType type, uint opCode)
    {
        PartSession session = new();
        session.Sent = (_, _) =>
        {
            session.Emit(Refusal(sequenceId, type, opCode));
            session.Emit(Frame(new PartHeader { Tag = 1 }));
            session.Emit(Item(2, last: true));
            session.Emit(Refusal(Sequence)); // after the end
            return Task.CompletedTask;
        };

        (PartHeader header, List<PartItem> items) = await session.RequestWithStreamAsync<PartHeader, PartItem>(Request(), static _ => true)
            .WaitAsync(s_deadline);

        Assert.Equal((1, 2), (header.Tag, Assert.Single(items).Tag));
        header.Dispose();
        items[0].Dispose();
        AssertNothingLeft(session);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenTheRequestHasNoSequenceId_IgnoresDirectives()
    {
        // Only a session that is not a TransportSession leaves an unset sequence id as it is.
        Mock<ITransportSession> session = new();
        _ = session.SetupGet(s => s.IsConnected).Returns(true);
        _ = session.Setup(s => s.SendAsync(It.IsAny<IPacket>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                foreach (byte[] frame in (byte[][])[Refusal(0), Frame(new PartHeader { Tag = 1 }, 0), Item(2, last: true, sequenceId: 0)])
                {
                    using BufferLease lease = BufferLease.CopyFrom(frame);
                    session.Raise(s => s.OnMessageReceived += null, session.Object, (IBufferLease)lease);
                }
            })
            .Returns(Task.CompletedTask);

        (PartHeader header, List<PartItem> items) = await session.Object
            .RequestWithStreamAsync<PartHeader, PartItem>(new PartRequest(), static _ => true).WaitAsync(s_deadline);

        using (header)
        {
            using PartItem only = Assert.Single(items);
            Assert.Equal(2, only.Tag);
        }
    }

    [Fact]
    public async Task RequestWithStream_WithTwoStreamsOfOneType_HandsEveryItemToBoth()
    {
        PartSession session = new();
        session.Sent = (_, _) =>
        {
            Array.ForEach([Frame(new PartHeader { Tag = 1 }), Item(2), Item(3, last: true)], session.Emit);
            return Task.CompletedTask;
        };

        (PartHeader header, List<PartItem> first, List<PartItem> second) = await session
            .RequestWithStreamAsync<PartHeader, PartItem, PartItem>(Request(), static _ => true, static item => item.Tag != 2)
            .WaitAsync(s_deadline);

        Assert.Equal([2, 3], first.Select(static item => item.Tag));
        Assert.Equal([3], second.Select(static item => item.Tag));
        header.Dispose();
        first.Concat(second).ToList().ForEach(static item => item.Dispose());
        AssertNothingLeft(session);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WithHeaderAndItemsOfOneType_HandsTheFirstFrameToBoth()
    {
        PartSession session = new();
        session.Sent = (_, _) =>
        {
            Array.ForEach([Item(2), Item(3, last: true)], session.Emit);
            return Task.CompletedTask;
        };

        (PartItem header, List<PartItem> items) = await session.RequestWithStreamAsync<PartItem, PartItem>(Request(), static _ => true)
            .WaitAsync(s_deadline);

        Assert.Equal(2, header.Tag);
        Assert.Equal([2, 3], items.Select(static item => item.Tag));
        Assert.NotSame(header, items[0]);
        header.Dispose();
        items.ForEach(static item => item.Dispose());
        AssertNothingLeft(session);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenFramesFollowTheEndOfAPart_DoesNotReadThem()
    {
        PartSession session = new();
        byte[][] frames = [Item(2, last: true), Item(3), Item(4), Frame(new PartHeader { Tag = 1 })];
        int before = PartLedger.Made;
        session.Sent = (_, _) =>
        {
            Array.ForEach(frames, session.Emit);
            return Task.CompletedTask;
        };

        (PartHeader header, List<PartItem> items) = await session.RequestWithStreamAsync<PartHeader, PartItem>(Request(), static _ => true)
            .WaitAsync(s_deadline);

        Assert.Equal(2, PartLedger.Made - before);
        header.Dispose();
        Assert.Single(items).Dispose();
        AssertNothingLeft(session);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenAFrameCannotBeRead_ReportsItAndGoesOn()
    {
        using DiagnosticCapture capture = new(DiagnosticsEvents.Subscriptions.HandlerFailed);
        PartSession session = new();
        session.Sent = (_, _) =>
        {
            session.Emit(Item(9)[..(PacketConstants.HeaderSize + 1)]);
            session.Emit(Frame(new PartHeader { Tag = 1 }));
            session.Emit(Item(2, last: true));
            return Task.CompletedTask;
        };

        (PartHeader header, List<PartItem> items) = await session.RequestWithStreamAsync<PartHeader, PartItem>(Request(), static _ => true)
            .WaitAsync(s_deadline);

        Assert.NotEmpty(capture.Events);
        header.Dispose();
        Assert.Single(items).Dispose();
        AssertNothingLeft(session);
    }

    [Theory]
    [InlineData(Send.Fails)]
    [InlineData(Send.IsCancelled)]
    [InlineData(Send.TimesOut)]
    public async Task RequestWithStreamAsync_WhenTheSendEndsBadlyAfterAnswers_ReleasesThem(Send send)
    {
        using CancellationTokenSource cts = new();
        PartSession session = new();
        TaskCompletionSource never = new();
        session.Sent = (_, _) =>
        {
            session.Emit(Frame(new PartHeader { Tag = 1 }));
            session.Emit(Item(2));
            if (send == Send.IsCancelled)
            {
                cts.Cancel();
            }

            return send == Send.Fails ? Task.FromException(new IOException("The send failed.")) : never.Task;
        };

        Task call = session.RequestWithStreamAsync<PartHeader, PartItem>(
            Request(), static _ => true, send == Send.TimesOut ? 50 : LongTimeoutMs, ct: cts.Token);
        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => call.WaitAsync(s_deadline));

        switch (send)
        {
            case Send.Fails:
                _ = Assert.IsType<IOException>(Assert.IsType<NetworkException>(error).InnerException);
                break;
            case Send.IsCancelled:
                Assert.True(call.IsCanceled);
                break;
            default:
                Assert.Contains("(send phase)", Assert.IsType<TimeoutException>(error).Message, StringComparison.Ordinal);
                break;
        }

        AssertNothingLeft(session);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenCallsFail_LeavesNoExceptionUnread()
    {
        const string marker = "unread by the header stream";
        ConcurrentQueue<Exception> unread = new();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.ToString().Contains(marker, StringComparison.Ordinal))
            {
                unread.Enqueue(args.Exception);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await FailCallsAsync(marker);
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        Assert.Empty(unread);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RequestWithStreamAsync_WithManyCallsEndingInEveryWay_GivesEachItsOwnOutcome(int seed)
    {
        // The first session drops while its calls run, the second only when nothing else is left to end them.
        PartSession[] sessions = [new(), new()];
        IOException dropped = new("dropped");
        Call[] calls = [.. Enumerable.Range(1, 64).Select(id => new Call(id, sessions[id % 2], new Random((seed * 1000) + id)))];

        Task[] threads = [.. Enumerable.Range(0, 8).Select(thread => Task.Run(() =>
        {
            foreach (Call call in calls.Where(call => call.Id % 8 == thread))
            {
                call.Start();
            }

            Random random = new((seed * 100) + thread);
            for (List<Call> open = [.. calls.Where(call => call.Id % 8 == thread)]; open.Count > 0;)
            {
                Call next = open[random.Next(open.Count)];
                if (!next.Step())
                {
                    _ = open.Remove(next);
                }

                if (thread == 0 && random.Next(20) == 0)
                {
                    sessions[0].Drop(dropped);
                }
            }
        }))];
        await Task.WhenAll(threads).WaitAsync(TimeSpan.FromSeconds(30));
        await Task.WhenAll(calls.Where(static call => call.EndsByItself).Select(static call => call.Outcome)).WaitAsync(TimeSpan.FromSeconds(30));
        Array.ForEach(sessions, session => session.Drop(dropped));
        string?[] faults = await Task.WhenAll(calls.Select(static call => call.Outcome)).WaitAsync(TimeSpan.FromSeconds(30));

        Array.ForEach(calls, static call => call.Dispose());
        Assert.All(faults, Assert.Null);
        Array.ForEach(sessions, AssertNothingLeft);
    }

    private static async Task FailCallsAsync(string marker)
    {
        PartSession session = new();
        for (int i = 0; i < 20; i++)
        {
            Task call = CallAsync(session, 3);
            session.Drop(new IOException(marker));
            _ = await Assert.ThrowsAsync<NetworkException>(() => call.WaitAsync(s_deadline));

            // A send that is left behind by a cancellation and fails later.
            using CancellationTokenSource cts = new();
            TaskCompletionSource send = new();
            session.Sent = (_, _) => send.Task;
            call = session.RequestWithStreamAsync<PartHeader, PartItem>(Request(), static _ => true, ct: cts.Token);
            await cts.CancelAsync();
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(s_deadline));
            send.SetException(new IOException(marker));
            session.Sent = null;
        }
    }

    private static Task CallAsync(PartSession session, int streams) => streams switch
    {
        1 => session.RequestWithStreamAsync<PartHeader, PartItem>(Request(), static _ => true, LongTimeoutMs),
        2 => session.RequestWithStreamAsync<PartHeader, PartItem, PartOther>(Request(), static _ => true, static _ => true, LongTimeoutMs),
        _ => session.RequestWithStreamAsync<PartHeader, PartItem, PartOther, PartItem>(
            Request(), static _ => true, static _ => true, static _ => true, LongTimeoutMs)
    };

    private static void AssertNothingLeft(PartSession session)
    {
        Assert.Equal(0, PartLedger.Live);
        Assert.Equal(0, PartLedger.ReleasedTwice);
        Assert.Equal(0, session.HandlerCount);
    }

    private static PartRequest Request(ushort sequenceId = Sequence)
    {
        PartRequest request = new();
        request.Header = request.Header with { SequenceId = sequenceId };
        return request;
    }

    private static byte[] Item(int tag, bool last = false, ushort sequenceId = Sequence)
        => Frame(new PartItem { Tag = tag, IsEndOfStream = last }, sequenceId);

    private static byte[] Refusal(ushort sequenceId, ControlType type = ControlType.FAIL, uint opCode = 0)
    {
        Directive directive = new();
        directive.Initialize(type, ProtocolReason.RATE_LIMITED, ProtocolAdvice.RETRY, sequenceId, arg0: opCode);
        return Frame(directive, sequenceId);
    }

    /// <summary>Serializes <paramref name="packet"/> and gives it back.</summary>
    private static byte[] Frame(IPacket packet, ushort sequenceId = Sequence)
    {
        byte[] frame = packet.Serialize();
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan((int)PacketHeaderOffset.SequenceId), sequenceId);
        (packet as IDisposable)?.Dispose();
        return frame;
    }

    /// <summary>One call of the many, with the way it is meant to end and what the server does for it, step by step.</summary>
    private sealed class Call(int id, PartSession session, Random random) : IDisposable
    {
        private const int Items = 4;

        private readonly CancellationTokenSource _cts = new();
        private readonly End _end = (End)random.Next(5);
        private readonly int _stopAfter = random.Next(Items + 1);
        private int _step;

        private enum End
        {
            Answered,
            Refused,
            Cancelled,
            TimedOut,
            Dropped
        }

        public int Id => id;

        public bool EndsByItself => _end != End.Dropped;

        public Task<string?> Outcome { get; private set; } = Task.FromResult<string?>("not started");

        private ushort SequenceId => (ushort)(5000 + id);

        public void Start() => this.Outcome = this.RunAsync();

        // Not at the end of the call: a drop may end it before Step cancels it.
        public void Dispose() => _cts.Dispose();

        /// <summary>Sends the next frame of the answer, or ends the call; false when there is no more to do.</summary>
        public bool Step()
        {
            int step = _step++;
            if (_end != End.Answered && step == _stopAfter)
            {
                if (_end == End.Refused)
                {
                    session.Emit(Refusal(this.SequenceId));
                }
                else if (_end == End.Cancelled)
                {
                    _cts.Cancel();
                }

                return false;
            }

            session.Emit(step == 0
                ? Frame(new PartHeader { Tag = this.TagOf(0) }, this.SequenceId)
                : Item(this.TagOf(step), last: step == Items, this.SequenceId));
            return step < Items;
        }

        private int TagOf(int step) => (id * 100) + step + 1;

        // Null when the call ended as it was meant to; otherwise what was wrong with it.
        private async Task<string?> RunAsync()
        {
            try
            {
                (PartHeader header, List<PartItem> items) = await session.RequestWithStreamAsync<PartHeader, PartItem>(
                    Request(this.SequenceId), static _ => true, _end == End.TimedOut ? 300 : LongTimeoutMs, ct: _cts.Token).ConfigureAwait(false);
                bool own = header.Tag == this.TagOf(0) && items.Select(static item => item.Tag).SequenceEqual(Enumerable.Range(1, Items).Select(this.TagOf));
                header.Dispose();
                items.ForEach(static item => item.Dispose());
                return own && _end == End.Answered ? null : $"{_end} but answered, own={own}";
            }
            catch (RequestRejectedException refusal) when (_end == End.Refused && refusal.SequenceId == this.SequenceId)
            {
                return null;
            }
            catch (OperationCanceledException) when (_end == End.Cancelled)
            {
                return null;
            }
            catch (TimeoutException) when (_end == End.TimedOut)
            {
                return null;
            }
            catch (NetworkException error) when (error.InnerException is IOException && session.Dropped)
            {
                return null;
            }
            catch (Exception ex)
            {
                return $"{_end} but {ex}";
            }
        }
    }

    /// <summary>A session without a network: a test decides what a send does and raises what arrives.</summary>
    private sealed class PartSession : TransportSession
    {
        public override TransportOptions Options { get; } = new();

        public override bool IsConnected => true;

        public Func<IPacket, CancellationToken, Task>? Sent { get; set; }

        public bool Dropped { get; private set; }

        public int HandlerCount => Count(this.OnMessageReceived) + Count(this.OnDisconnected) - 1; // the reconnect supervisor watches too

        public override event EventHandler? OnConnected { add { } remove { } }

        public override event EventHandler<Exception>? OnDisconnected;

        public override event EventHandler<IBufferLease>? OnMessageReceived;

        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public void Emit(byte[] frame)
        {
            using BufferLease lease = BufferLease.CopyFrom(frame);
            this.OnMessageReceived?.Invoke(this, lease);
        }

        public void Drop(Exception error)
        {
            this.Dropped = true;
            this.OnDisconnected?.Invoke(this, error);
        }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
            => this.Sent?.Invoke(packet, ct) ?? Task.CompletedTask;

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override void ResetSequenceCounters()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }

        private static int Count(Delegate? handlers) => handlers?.GetInvocationList().Length ?? 0;
    }
}
