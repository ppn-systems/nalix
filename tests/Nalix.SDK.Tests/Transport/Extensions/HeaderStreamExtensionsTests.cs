// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Extensions;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed partial class HeaderStreamExtensionsTests
{
    public HeaderStreamExtensionsTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task RequestWithStreamAsync_OneStream_StampsRequestAndCorrelatesReplies()
    {
        HeaderStreamRequest request = new();
        Assert.Equal(0, request.Header.SequenceId);

        HeaderStreamDetail header = new() { Total = 2 };
        HeaderStreamItem itemA = new() { Value = 1 };
        HeaderStreamItem itemB = new() { Value = 2, IsEndOfStream = true };

        FakeHeaderStreamSession session = new(attempt =>
        {
            ushort seq = 1; // first stamp on a fresh session's counter
            header.Header = header.Header with { SequenceId = seq };
            itemA.Header = itemA.Header with { SequenceId = seq };
            itemB.Header = itemB.Header with { SequenceId = seq };
            return [header, itemA, itemB];
        });

        (HeaderStreamDetail resultHeader, List<HeaderStreamItem> items) = await session
            .RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(request, static i => i.Value != 0);

        Assert.Equal(1, request.Header.SequenceId);
        Assert.Equal(2, resultHeader.Total);
        Assert.Collection(items,
            i => Assert.Equal(1, i.Value),
            i => Assert.Equal(2, i.Value));
    }

    [Fact]
    public async Task RequestWithStreamAsync_OneStream_FiltersSentinelItems()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 5 };

        HeaderStreamDetail header = new() { Total = 0 };
        header.Header = header.Header with { SequenceId = 5 };
        HeaderStreamItem sentinel = new() { Value = 0, IsEndOfStream = true };
        sentinel.Header = sentinel.Header with { SequenceId = 5 };

        FakeHeaderStreamSession session = new(_ => [header, sentinel]);

        (HeaderStreamDetail _, List<HeaderStreamItem> items) = await session
            .RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(request, static i => i.Value != 0);

        Assert.Empty(items);
    }

    [Fact]
    public async Task RequestWithStreamAsync_TwoStreams_PopulatesBothIndependently()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 7 };

        HeaderStreamDetail header = new() { Total = 1 };
        header.Header = header.Header with { SequenceId = 7 };
        HeaderStreamItem item1 = new() { Value = 10, IsEndOfStream = true };
        item1.Header = item1.Header with { SequenceId = 7 };
        HeaderStreamOtherItem item2A = new() { Tag = "a" };
        item2A.Header = item2A.Header with { SequenceId = 7 };
        HeaderStreamOtherItem item2B = new() { Tag = "b", IsEndOfStream = true };
        item2B.Header = item2B.Header with { SequenceId = 7 };

        FakeHeaderStreamSession session = new(_ => [header, item1, item2A, item2B]);

        (HeaderStreamDetail _, List<HeaderStreamItem> items1, List<HeaderStreamOtherItem> items2) = await session
            .RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem, HeaderStreamOtherItem>(
                request, static i => i.Value != 0, static i => !string.IsNullOrEmpty(i.Tag));

        NullableAssert(items1, items2);

        static void NullableAssert(List<HeaderStreamItem> items1, List<HeaderStreamOtherItem> items2)
        {
            HeaderStreamItem only1 = Assert.Single(items1);
            Assert.Equal(10, only1.Value);
            Assert.Collection(items2,
                i => Assert.Equal("a", i.Tag),
                i => Assert.Equal("b", i.Tag));
        }
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenItemArrivesAfterEndOfStream_LeavesItOut()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 8 };

        HeaderStreamDetail header = new() { Total = 1 };
        header.Header = header.Header with { SequenceId = 8 };
        HeaderStreamItem last = new() { Value = 1, IsEndOfStream = true };
        last.Header = last.Header with { SequenceId = 8 };
        HeaderStreamItem late = new() { Value = 2 };
        late.Header = late.Header with { SequenceId = 8 };

        FakeHeaderStreamSession session = new(_ => [header, last, late]);

        (HeaderStreamDetail _, List<HeaderStreamItem> items) = await session
            .RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(request, static i => i.Value != 0);

        HeaderStreamItem only = Assert.Single(items);
        Assert.Equal(1, only.Value);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenSendFails_HeaderTaskFaultsInsteadOfHanging()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 9 };

        FailingHeaderStreamSession session = new();

        await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(
            () => session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(request, static _ => true));
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenCancelledDuringSend_ThrowsOperationCanceled()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 12 };

        CancellingHeaderStreamSession session = new();
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(
                request, static _ => true, ct: cts.Token));
    }

    [Fact]
    public async Task RequestWithStreamAsync_TwoStreams_WhenCancelledDuringSend_ThrowsOperationCanceled()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 13 };

        CancellingHeaderStreamSession session = new();
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem, HeaderStreamOtherItem>(
                request, static _ => true, static _ => true, ct: cts.Token));
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenStreamTimesOut_DisposesReceivedHeaderAndItems()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 11 };

        HeaderStreamDetail header = new() { Total = 2 };
        header.Header = header.Header with { SequenceId = 11 };
        HeaderStreamItem partial = new() { Value = 1 };
        partial.Header = partial.Header with { SequenceId = 11 };

        // The end-of-stream item never arrives, so the call times out holding the header and one item.
        FakeHeaderStreamSession session = new(_ => [header, partial]);
        HeaderStreamDetail.DisposeCount = 0;
        HeaderStreamItem.DisposeCount = 0;

        _ = await Assert.ThrowsAsync<TimeoutException>(
            () => session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(
                request, static i => i.Value != 0, timeoutMs: 100));

        Assert.Equal(1, HeaderStreamDetail.DisposeCount);
        Assert.Equal(1, HeaderStreamItem.DisposeCount);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenItemFilterThrows_FailsWithFilterErrorAndDisposesItem()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 12 };

        HeaderStreamDetail header = new() { Total = 1 };
        header.Header = header.Header with { SequenceId = 12 };
        HeaderStreamItem last = new() { Value = 1, IsEndOfStream = true };
        last.Header = last.Header with { SequenceId = 12 };

        FakeHeaderStreamSession session = new(_ => [header, last]);
        HeaderStreamDetail.DisposeCount = 0;
        HeaderStreamItem.DisposeCount = 0;

        // A filter that throws must fail the call at once, like a throwing predicate on RequestAsync,
        // rather than leave it waiting for the timeout with the item never released.
        Task call = session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(
            request, static _ => throw new InvalidOperationException("filter failed"), timeoutMs: 10_000);

        Task finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(call, finished);
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        Assert.Equal("filter failed", ex.Message);
        Assert.Equal(1, HeaderStreamDetail.DisposeCount);
        Assert.Equal(1, HeaderStreamItem.DisposeCount);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenSessionDisconnectsMidStream_ThrowsNetworkExceptionAndDisposesReceived()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 13 };

        HeaderStreamDetail header = new() { Total = 2 };
        header.Header = header.Header with { SequenceId = 13 };
        HeaderStreamItem partial = new() { Value = 1 };
        partial.Header = partial.Header with { SequenceId = 13 };

        // The header and one item arrive, then the connection drops before the end-of-stream item.
        DisconnectingHeaderStreamSession session = new([header, partial]);
        HeaderStreamDetail.DisposeCount = 0;
        HeaderStreamItem.DisposeCount = 0;
        int handlersBefore = session.DisconnectHandlerCount;

        Task call = session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(
            request, static i => i.Value != 0, timeoutMs: 10_000);

        session.RaiseDisconnected(new IOException("connection reset"));

        // A dropped session cannot deliver the rest of the stream, so the call must fail at once with
        // NetworkException, as RequestAsync and StreamAsync do, instead of waiting out the full timeout.
        Task finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(call, finished);
        NetworkException ex = await Assert.ThrowsAsync<NetworkException>(() => call);
        _ = Assert.IsType<IOException>(ex.InnerException);
        Assert.Equal(1, HeaderStreamDetail.DisposeCount);
        Assert.Equal(1, HeaderStreamItem.DisposeCount);
        Assert.Equal(handlersBefore, session.DisconnectHandlerCount);
    }

    [Fact]
    public async Task RequestWithStreamAsync_TwoStreams_WhenSessionDisconnects_ThrowsNetworkException()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 14 };
        HeaderStreamDetail header = new() { Total = 2 };
        header.Header = header.Header with { SequenceId = 14 };

        DisconnectingHeaderStreamSession session = new([header]);
        int handlersBefore = session.DisconnectHandlerCount;

        Task call = session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem, HeaderStreamOtherItem>(
            request, static _ => true, static _ => true, timeoutMs: 10_000);

        session.RaiseDisconnected(new IOException("connection reset"));

        Task finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(call, finished);
        NetworkException ex = await Assert.ThrowsAsync<NetworkException>(() => call);
        _ = Assert.IsType<IOException>(ex.InnerException);
        Assert.Equal(handlersBefore, session.DisconnectHandlerCount);
    }

    [Fact]
    public async Task RequestWithStreamAsync_ThreeStreams_WhenSessionDisconnects_ThrowsNetworkException()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 15 };
        HeaderStreamDetail header = new() { Total = 3 };
        header.Header = header.Header with { SequenceId = 15 };

        DisconnectingHeaderStreamSession session = new([header]);
        int handlersBefore = session.DisconnectHandlerCount;

        Task call = session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem, HeaderStreamOtherItem, HeaderStreamThirdItem>(
            request, static _ => true, static _ => true, static _ => true, timeoutMs: 10_000);

        session.RaiseDisconnected(new IOException("connection reset"));

        Task finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(call, finished);
        NetworkException ex = await Assert.ThrowsAsync<NetworkException>(() => call);
        _ = Assert.IsType<IOException>(ex.InnerException);
        Assert.Equal(handlersBefore, session.DisconnectHandlerCount);
    }

    [Fact]
    public async Task RequestWithStreamAsync_WhenHeaderAndStreamEachFitTimeout_CompletesInsteadOfSharingOneBudget()
    {
        HeaderStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 21 };

        HeaderStreamDetail header = new() { Total = 1 };
        header.Header = header.Header with { SequenceId = 21 };
        HeaderStreamItem last = new() { Value = 1, IsEndOfStream = true };
        last.Header = last.Header with { SequenceId = 21 };

        LateReplyHeaderStreamSession session = new();

        // timeoutMs covers the header, and separately the stream once it is awaited. The header and the stream
        // each arrive well inside that budget, but together they take longer than one timeoutMs.
        Task<(HeaderStreamDetail Header, List<HeaderStreamItem> Items1)> call = session
            .RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(request, static i => i.Value != 0, timeoutMs: 3000);

        await Task.Delay(1800, TestContext.Current.CancellationToken);
        session.Deliver(header);
        await Task.Delay(1800, TestContext.Current.CancellationToken);
        session.Deliver(last);

        (HeaderStreamDetail resultHeader, List<HeaderStreamItem> items) = await call;

        Assert.Equal(1, resultHeader.Total);
        _ = Assert.Single(items);
    }

    private sealed class FakeHeaderStreamSession(Func<int, IPacket[]> responseFactory) : TransportSession
    {
        private int _sendCount;

        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected { add { } remove { } }
        public override event EventHandler<Exception>? OnDisconnected { add { } remove { } }
        public override event EventHandler<IBufferLease>? OnMessageReceived;
        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            int attempt = Interlocked.Increment(ref _sendCount);
            foreach (IPacket response in responseFactory(attempt))
            {
                byte[] data = response.Serialize();
                using BufferLease lease = BufferLease.CopyFrom(data);
                this.OnMessageReceived?.Invoke(this, lease);
            }

            return Task.CompletedTask;
        }

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }

    private sealed class LateReplyHeaderStreamSession : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected { add { } remove { } }
        public override event EventHandler<Exception>? OnDisconnected { add { } remove { } }
        public override event EventHandler<IBufferLease>? OnMessageReceived;
        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public void Deliver(IPacket response)
        {
            using BufferLease lease = BufferLease.CopyFrom(response.Serialize());
            this.OnMessageReceived?.Invoke(this, lease);
        }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }

    private sealed class FailingHeaderStreamSession : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected { add { } remove { } }
        public override event EventHandler<Exception>? OnDisconnected { add { } remove { } }
        public override event EventHandler<IBufferLease>? OnMessageReceived { add { } remove { } }
        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
            => throw new InvalidOperationException("simulated send failure");

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }

    private sealed class CancellingHeaderStreamSession : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected { add { } remove { } }
        public override event EventHandler<Exception>? OnDisconnected { add { } remove { } }
        public override event EventHandler<IBufferLease>? OnMessageReceived { add { } remove { } }
        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
            => Task.FromCanceled(ct);

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }

    private sealed class DisconnectingHeaderStreamSession(IPacket[] responses) : TransportSession
    {
        private EventHandler<Exception>? _onDisconnected;
        private int _disconnectHandlerCount;

        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public int DisconnectHandlerCount => Volatile.Read(ref _disconnectHandlerCount);

        public override event EventHandler? OnConnected { add { } remove { } }
        public override event EventHandler<IBufferLease>? OnMessageReceived;
        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public override event EventHandler<Exception>? OnDisconnected
        {
            add
            {
                _onDisconnected += value;
                _ = Interlocked.Increment(ref _disconnectHandlerCount);
            }
            remove
            {
                _onDisconnected -= value;
                _ = Interlocked.Decrement(ref _disconnectHandlerCount);
            }
        }

        public void RaiseDisconnected(Exception error) => _onDisconnected?.Invoke(this, error);

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            foreach (IPacket response in responses)
            {
                byte[] data = response.Serialize();
                using BufferLease lease = BufferLease.CopyFrom(data);
                this.OnMessageReceived?.Invoke(this, lease);
            }

            return Task.CompletedTask;
        }

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HeaderStreamRequest : PacketBase<HeaderStreamRequest>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 0x7B10;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HeaderStreamDetail : PacketBase<HeaderStreamDetail>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 0x7B11;
        public static int DisposeCount;

        [SerializeOrder(0)]
        public int Total { get; set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _ = Interlocked.Increment(ref DisposeCount);
            }

            base.Dispose(disposing);
        }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HeaderStreamItem : PacketBase<HeaderStreamItem>, IPacketStaticOpcode, IPacketStreamable
    {
        public static ushort StaticOpCode => 0x7B12;
        public static int DisposeCount;

        [SerializeOrder(0)]
        public int Value { get; set; }

        [SerializeOrder(1)]
        public bool IsEndOfStream { get; set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _ = Interlocked.Increment(ref DisposeCount);
            }

            base.Dispose(disposing);
        }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HeaderStreamOtherItem : PacketBase<HeaderStreamOtherItem>, IPacketStaticOpcode, IPacketStreamable
    {
        public static ushort StaticOpCode => 0x7B13;

        [SerializeOrder(0)]
        public string Tag { get; set; } = string.Empty;

        [SerializeOrder(1)]
        public bool IsEndOfStream { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HeaderStreamThirdItem : PacketBase<HeaderStreamThirdItem>, IPacketStaticOpcode, IPacketStreamable
    {
        public static ushort StaticOpCode => 0x7B14;

        [SerializeOrder(0)]
        public int Code { get; set; }

        [SerializeOrder(1)]
        public bool IsEndOfStream { get; set; }
    }
}
