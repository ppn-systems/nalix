// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Memory;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Connections;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Connections;

/// <summary>
/// A write that has begun and does not end with success closes the connection, before the next writer gets the send lock.
/// A send that ends before its first byte is offered leaves the connection as it is.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionCutWriteTests : IDisposable
{
    public enum Shape
    {
        Direct,
        Lease,
        Batch,
        Fragmented,
        VarInt
    }

    private const byte First = 0x41;
    private const byte Second = 0x5B;

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);

    private readonly ConfigurationOptionsScope<NetworkSocketOptions> _options = new();
    private readonly List<IDisposable> _resources = [];

    public void Dispose()
    {
        SocketConnection.s_afterWriteFailedHook = null;

        foreach (IDisposable resource in _resources)
        {
            resource.Dispose();
        }

        _options.Dispose();
    }

    [Theory]
    [InlineData(Shape.Direct)]
    [InlineData(Shape.Lease)]
    [InlineData(Shape.Batch)]
    [InlineData(Shape.Fragmented)]
    [InlineData(Shape.VarInt)]
    public async Task SendAsync_WhenCancelledInTheMiddleOfAWrite_ClosesBeforeTheNextWriter(Shape shape)
    {
        (Connection connection, Socket peer) = this.CreateStalledPair(shape);
        using ClosedProbe closed = new(connection);
        using CancellationTokenSource cts = new();

        Task first = Send(connection, shape, cts.Token);
        WaitForBytes(peer, first);
        Task second = SendMarker(connection);
        second.IsCompleted.Should().BeFalse("the second send must wait for the lock");

        cts.Cancel();

        _ = await FluentActions.Awaiting(() => first.WaitAsync(s_deadline)).Should().ThrowAsync<OperationCanceledException>();
        await second.WaitAsync(s_deadline);
        AssertCutFrame(peer, shape);
        closed.AssertRaisedOnce();
    }

    [Fact]
    public async Task SendAsync_WhenItsTokenIsCancelledBehindTheLock_ThrowsOperationCanceledException()
    {
        // Longer than every wait here: only the token can end the send.
        _options.Options.SendTimeoutMs = (int)(3 * s_deadline).TotalMilliseconds;
        (Connection connection, Socket peer) = this.CreateStalledPair(Shape.Direct);
        using CancellationTokenSource cts = new();

        Task first = await StartDirectSend(connection, Shape.Direct, lockHeldAtTheCall: true, cts.Token);
        WaitForBytes(peer, first);
        cts.Cancel();

        _ = await FluentActions.Awaiting(() => first.WaitAsync(s_deadline)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SendAsync_WhenTheSocketCallThrows_Closes()
    {
        (Connection connection, _) = this.CreatePair();
        using ClosedProbe closed = new(connection);
        ((IConnection.ISocketTransport)connection).Socket.Dispose();

        _ = await FluentActions.Awaiting(async () => await ((IConnection)connection).Transport.SendAsync(Marker()))
                               .Should().ThrowAsync<Exception>();

        closed.AssertRaisedOnce();
    }

    [Theory]
    [InlineData(Shape.Direct, false)]
    [InlineData(Shape.Fragmented, false)]
    [InlineData(Shape.VarInt, false)]
    [InlineData(Shape.Direct, true)]
    public async Task SendAsync_WhenSendTimeoutEndsAWrite_ThrowsTimeoutExceptionAndCloses(Shape shape, bool lockHeldAtTheCall)
    {
        _options.Options.SendTimeoutMs = 500;
        (Connection connection, Socket peer) = this.CreateStalledPair(shape);
        using ClosedProbe closed = new(connection);

        // The connection is disposed only once the close handler returns, so after the filter of the send has run.
        Task first = await StartDirectSend(connection, shape, lockHeldAtTheCall);
        WaitForBytes(peer, first);
        Task second = SendMarker(connection);

        _ = await FluentActions.Awaiting(() => first.WaitAsync(s_deadline)).Should().ThrowExactlyAsync<TimeoutException>();
        await second.WaitAsync(s_deadline);
        AssertCutFrame(peer, shape);
        closed.AssertRaisedOnce();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_WhenTheConnectionIsDisposedBeforeTheTimeoutIsReported_ThrowsTimeoutException(bool lockHeldAtTheCall)
    {
        _options.Options.SendTimeoutMs = 500;
        (Connection connection, Socket peer) = this.CreateStalledPair(Shape.Direct);
        Socket server = ((IConnection.ISocketTransport)connection).Socket;
        SocketConnection.s_afterWriteFailedHook = socket =>
        {
            if (ReferenceEquals(socket.Socket, server))
            {
                connection.Dispose();
            }
        };

        Task first = await StartDirectSend(connection, Shape.Direct, lockHeldAtTheCall);
        WaitForBytes(peer, first);

        _ = await FluentActions.Awaiting(() => first.WaitAsync(s_deadline)).Should().ThrowExactlyAsync<TimeoutException>();
        connection.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task Send_WhenSendTimeoutEndsAWrite_TheWaitingSendWritesNothing()
    {
        _options.Options.SendTimeoutMs = 500;
        (Connection connection, Socket peer) = this.CreateStalledPair(Shape.Direct);
        using ClosedProbe closed = new(connection);

        Task first = Task.Run(() => ((IConnection)connection).Transport.Send(Payload(31_000)));
        WaitForBytes(peer, first);
        Task second = SendMarker(connection);

        _ = await FluentActions.Awaiting(() => first.WaitAsync(s_deadline)).Should().ThrowExactlyAsync<TimeoutException>();
        await second.WaitAsync(s_deadline);
        AssertCutFrame(peer, Shape.Direct);
        closed.AssertRaisedOnce();
    }

    [Fact]
    public async Task SendAsync_WhenTheTimerExpiresAfterTheFrameWasWritten_Succeeds()
    {
        _options.Options.SendTimeoutMs = 200;
        (Connection connection, Socket peer) = this.CreatePair();
        using CountingProtocol protocol = new();

        // The gate reuses one source for the sends without a caller token: the one handed back here times the next send.
        ConnectionSendGate gate =
            (ConnectionSendGate)await ((IConnection)connection).Transport.AcquireSendLockAsync(CancellationToken.None);
        CancellationTokenSource source = gate.AcquireTimeout(200, CancellationToken.None, out bool pooled)!;
        ConnectionBacking? open = new();
        gate.ReleaseTimeout(source, pooled, ref open);
        await gate.DisposeAsync();

        // Runs inline once the write has succeeded. An assertion here would be swallowed by the dispatch.
        bool expired = false;
        protocol.OnSent = () => expired = source.Token.WaitHandle.WaitOne(s_deadline);
        connection.MessageProcessed += protocol.PostProcessMessage;

        await ((IConnection)connection).Transport.SendAsync(Marker());

        expired.Should().BeTrue("the timer of the send must have expired before the send ended");
        ReadFrame(peer).Should().Equal(Marker());
    }

    [Fact]
    public async Task SendAsync_WhenTheMessageIsFragmented_RaisesTheSentCallbackOnce()
    {
        (Connection connection, Socket peer) = this.CreatePair();
        using CountingProtocol protocol = new();
        int sent = 0;
        protocol.OnSent = () => sent++;
        connection.MessageProcessed += protocol.PostProcessMessage;
        Task<byte[]> received = Task.Run(() => ReadUntilMarker(peer));

        await ((IConnection)connection).Transport.SendAsync(Payload(100_000));

        sent.Should().Be(1);
        await ((IConnection)connection).Transport.SendAsync(Marker());
        _ = await received.WaitAsync(s_deadline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_WhenTheTokenIsCancelledAtTheCall_LeavesTheConnectionOpen(bool directSend)
    {
        (Connection connection, Socket peer) = this.CreatePair();
        IConnection.ITransport transport = ((IConnection)connection).Transport;
        using ClosedProbe closed = new(connection);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Func<Task> send = async () =>
        {
            if (directSend)
            {
                await transport.SendAsync(Payload(64), cts.Token);
            }
            else
            {
                await transport.SendAsyncCore(Payload(64), cts.Token);
            }
        };

        _ = await send.Should().ThrowAsync<OperationCanceledException>();
        await transport.SendAsync(Marker());

        ReadFrame(peer).Should().Equal(Marker());
        closed.AssertNotRaised();
    }

    [Theory]
    [InlineData(Shape.Fragmented)]
    [InlineData(Shape.Batch)]
    public async Task SendAsync_WhenTheTokenIsCancelledBetweenTwoWrites_LeavesTheConnectionOpen(Shape shape)
    {
        (Connection connection, Socket peer) = this.CreatePair();
        IConnection.ITransport transport = ((IConnection)connection).Transport;
        using ClosedProbe closed = new(connection);
        using CancellationTokenSource cts = new();

        // Three frames of 30,000 bytes are two blocks of a batch; 100,000 bytes are four fragments.
        IBufferLease[] frames = [.. Enumerable.Range(0, 3).Select(static _ => BufferLease.CopyFrom(Payload(30_000)))];
        using SpyBufferPool pool = SpyBufferPool.Install();
        AsyncLocal<bool> sending = new();
        int rents = 0;

        // Every fragment and every block rents its buffer just before its write: cancel before the second one.
        pool.OnRent = () =>
        {
            if (sending.Value && ++rents == 2)
            {
                cts.Cancel();
            }
        };

        Task<byte[]> received = Task.Run(() => ReadUntilMarker(peer));
        Func<Task> send = async () =>
        {
            sending.Value = true;
            if (shape == Shape.Batch)
            {
                await transport.SendAsyncCore(frames, cts.Token);
            }
            else
            {
                await transport.SendAsync(Payload(100_000), cts.Token);
            }
        };

        _ = await send.Should().ThrowAsync<OperationCanceledException>();
        sending.Value = false;
        await transport.SendAsync(Marker());

        rents.Should().Be(2);
        (await received.WaitAsync(s_deadline)).Should().NotBeEmpty();
        closed.AssertNotRaised();

        foreach (IBufferLease frame in frames)
        {
            frame.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_WhenAWriteFailsAfterUnwrap_DoesNotShutTheSocketDown()
    {
        (Connection connection, Socket peer) = this.CreateStalledPair(Shape.Direct);
        using CancellationTokenSource cts = new();
        Task first = Send(connection, Shape.Direct, cts.Token);
        WaitForBytes(peer, first);

        Socket detached = ((IConnection.ISocketTransport)connection).Unwrap();
        cts.Cancel();
        _ = await FluentActions.Awaiting(() => first.WaitAsync(s_deadline)).Should().ThrowAsync<OperationCanceledException>();

        Task<byte[]> received = Task.Run(() => ReadUntilMarker(peer));
        _ = await detached.SendAsync(Marker(), SocketFlags.None).WaitAsync(s_deadline);
        _ = await received.WaitAsync(s_deadline);
    }

    private static byte[] Payload(int length)
    {
        byte[] payload = new byte[length];
        payload.AsSpan().Fill(First);
        return payload;
    }

    private static byte[] Marker()
    {
        byte[] marker = new byte[64];
        marker.AsSpan().Fill(Second);
        return marker;
    }

    private static async Task Send(Connection connection, Shape shape, CancellationToken token)
    {
        IConnection.ITransport transport = ((IConnection)connection).Transport;
        if (shape is Shape.Lease)
        {
            using BufferLease lease = BufferLease.Rent(31_000, zeroOnDispose: false, BufferLease.TransportHeadroom);
            Payload(31_000).CopyTo(lease.SpanFull);
            lease.CommitLength(31_000);
            await using IAsyncDisposable scope = await transport.AcquireSendLockAsync(CancellationToken.None);
            await transport.SendAsyncCore(lease, token);
        }
        else if (shape is Shape.Batch)
        {
            IBufferLease[] frames = [.. Enumerable.Range(0, 4).Select(static _ => BufferLease.CopyFrom(Payload(8_000)))];
            try
            {
                await using IAsyncDisposable scope = await transport.AcquireSendLockAsync(CancellationToken.None);
                await transport.SendAsyncCore(frames, token);
            }
            finally
            {
                foreach (IBufferLease frame in frames)
                {
                    frame.Dispose();
                }
            }
        }
        else
        {
            await transport.SendAsync(Payload(shape is Shape.Fragmented ? 100_000 : 31_000), token);
        }
    }

    /// <summary>
    /// Starts a direct send. With <paramref name="lockHeldAtTheCall"/> it has to wait for the send lock first, which is
    /// the other path that turns an expired send into a <see cref="TimeoutException"/>.
    /// </summary>
    private static async Task<Task> StartDirectSend(
        Connection connection, Shape shape, bool lockHeldAtTheCall, CancellationToken token = default)
    {
        if (!lockHeldAtTheCall)
        {
            return Send(connection, shape, token);
        }

        IAsyncDisposable scope = await ((IConnection)connection).Transport.AcquireSendLockAsync(CancellationToken.None);
        Task send = Send(connection, shape, token);
        await scope.DisposeAsync();
        return send;
    }

    private static async Task SendMarker(Connection connection)
    {
        IConnection.ITransport transport = ((IConnection)connection).Transport;
        await using IAsyncDisposable scope = await transport.AcquireSendLockAsync(CancellationToken.None);
        await transport.SendAsyncCore(Marker(), CancellationToken.None);
    }

    private static void WaitForBytes(Socket peer, Task send)
    {
        SpinWait.SpinUntil(() => peer.Available > 0, s_deadline).Should().BeTrue("a part of the frame must reach the wire");
        send.IsCompleted.Should().BeFalse("the peer does not read, so the write must block");
    }

    /// <summary>
    /// Reads everything up to the end of the stream: only a part of what the first send had to write, and nothing of the
    /// second send behind it.
    /// </summary>
    private static void AssertCutFrame(Socket peer, Shape shape)
    {
        List<byte> received = [];
        byte[] buffer = new byte[65_536];
        int read;
        while ((read = peer.Receive(buffer)) > 0)
        {
            received.AddRange(buffer.AsSpan(0, read));
        }

        received.Should().NotBeEmpty();
        received.Count.Should().BeLessThan(
            shape switch { Shape.Fragmented => 100_000, Shape.Batch => 4 * 8_002, _ => 31_000 },
            "the frame must stay cut");
        received.ToArray().AsSpan().IndexOf(Marker().AsSpan(0, 16)).Should().Be(-1, "nothing may follow a cut frame");
    }

    private static byte[] ReadFrame(Socket peer)
    {
        byte[] header = ReadExactly(peer, 2);
        return ReadExactly(peer, (header[0] | (header[1] << 8)) - 2);
    }

    /// <summary>Reads whole frames until the marker frame, which proves the stream is still in step.</summary>
    private static byte[] ReadUntilMarker(Socket peer)
    {
        List<byte> received = [];
        byte[] marker = Marker();
        byte[] buffer = new byte[65_536];
        while (!received.TakeLast(marker.Length).SequenceEqual(marker))
        {
            int read = peer.Receive(buffer);
            read.Should().BePositive("the stream must stay open");
            received.AddRange(buffer.AsSpan(0, read));
        }

        return [.. received];
    }

    private static byte[] ReadExactly(Socket socket, int length)
    {
        byte[] data = new byte[length];
        for (int offset = 0; offset < length;)
        {
            int read = socket.Receive(data, offset, length - offset, SocketFlags.None);
            read.Should().BePositive();
            offset += read;
        }

        return data;
    }

    private (Connection Connection, Socket Peer) CreateStalledPair(Shape shape)
    {
        (Connection connection, Socket peer) = this.CreatePair(bufferSize: 4096);
        if (shape is Shape.VarInt)
        {
            ((IConnection)connection).Transport.UseFraming(TransportFraming.VarIntLengthPrefixed);
        }

        return (connection, peer);
    }

    private (Connection Connection, Socket Peer) CreatePair(int bufferSize = 0)
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(listener);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ReceiveTimeout = (int)s_deadline.TotalMilliseconds
        };
        _resources.Add(peer);
        if (bufferSize > 0)
        {
            peer.ReceiveBufferSize = bufferSize;
        }

        peer.Connect((IPEndPoint)listener.LocalEndPoint!);
        Socket server = listener.Accept();
        if (bufferSize > 0)
        {
            server.SendBufferSize = bufferSize;
        }

        Connection connection = new(server, new Extractor());
        _resources.Add(connection);
        return (connection, peer);
    }

    /// <summary>
    /// Counts the close events. The handler blocks until the probe is asked, so the connection is not disposed while the
    /// sends still run: a send that ends quietly did so on the socket, not on a connection that was already gone.
    /// </summary>
    private sealed class ClosedProbe : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly ManualResetEventSlim _raised = new();
        private readonly Connection _connection;
        private int _count;

        public ClosedProbe(Connection connection)
        {
            _connection = connection;
            connection.ConnectionClosed += (_, _) =>
            {
                _ = Interlocked.Increment(ref _count);
                _raised.Set();
                _ = _release.Wait(3 * s_deadline);
            };
        }

        public void AssertRaisedOnce()
        {
            _raised.Wait(s_deadline).Should().BeTrue("the connection must close");
            _release.Set();
            SpinWait.SpinUntil(() => _connection.IsDisposed, s_deadline).Should().BeTrue();
            Volatile.Read(ref _count).Should().Be(1);
        }

        public void AssertNotRaised() => Volatile.Read(ref _count).Should().Be(0);

        public void Dispose() => _release.Set();
    }

    private sealed class Extractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
