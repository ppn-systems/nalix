// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Memory;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Connections;
using Xunit;

namespace Nalix.Integration.Tests.Tcp;

/// <summary>Every buffer an asynchronous TCP send rents goes back once, however the send ends.</summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.BufferPool)]
public sealed class TcpCutWriteBufferTests
{
    public enum Shape
    {
        Frame,
        Fragmented,
        Batch,
        VarInt
    }

    public enum End
    {
        Success,
        CancelledAtTheCall,
        CancelledWhileBlocked,
        PeerResetWhileBlocked,
        ShutDownForSending,
        SocketDisposed
    }

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);

    public static TheoryData<Shape, End> Cases
    {
        get
        {
            TheoryData<Shape, End> cases = [];
            foreach (Shape shape in Enum.GetValues<Shape>())
            {
                foreach (End end in Enum.GetValues<End>())
                {
                    cases.Add(shape, end);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SendAsync_HoweverItEnds_ReturnsEveryBufferOnce(Shape shape, End end)
    {
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        peer.Connect((IPEndPoint)listener.LocalEndPoint!);
        Socket server = listener.Accept();
        server.SendBufferSize = 4096;
        using Connection connection = new(server, new Extractor());
        IConnection.ITransport transport = ((IConnection)connection).Transport;
        if (shape is Shape.VarInt)
        {
            transport.UseFraming(TransportFraming.VarIntLengthPrefixed);
        }

        using CancellationTokenSource cts = new();
        using PoisonBufferPool pool = PoisonBufferPool.Install();
        IBufferLease[] frames = [.. Enumerable.Range(0, 4).Select(static _ => BufferLease.CopyFrom(new byte[8_000]))];

        if (end is End.CancelledAtTheCall)
        {
            cts.Cancel();
        }
        else if (end is End.ShutDownForSending)
        {
            server.Shutdown(SocketShutdown.Send);
        }
        else if (end is End.SocketDisposed)
        {
            server.Dispose();
        }

        Task drain = end is End.Success ? Task.Run(() => Drain(peer)) : Task.CompletedTask;

        Task send = Send(transport, shape, frames, cts.Token);
        if (end is End.CancelledWhileBlocked or End.PeerResetWhileBlocked)
        {
            SpinWait.SpinUntil(() => peer.Available > 0, s_deadline);
            Assert.False(send.IsCompleted);
            if (end is End.CancelledWhileBlocked)
            {
                cts.Cancel();
            }
            else
            {
                peer.LingerState = new LingerOption(true, 0);
                peer.Dispose();
            }
        }

        Exception? error = await Record.ExceptionAsync(() => send.WaitAsync(s_deadline));
        foreach (IBufferLease frame in frames)
        {
            frame.Dispose();
        }

        connection.Dispose();
        await drain.WaitAsync(s_deadline);

        Assert.IsNotType<TimeoutException>(error);
        Assert.Equal(end is End.CancelledAtTheCall or End.CancelledWhileBlocked, error is OperationCanceledException);
        Assert.True(pool.Rented > 0);
        Assert.Equal(0, pool.Outstanding);
        Assert.Equal(0, pool.ReturnedTwice);
        Assert.Equal(0, pool.WrittenAfterReturn);
    }

    private static async Task Send(IConnection.ITransport transport, Shape shape, IBufferLease[] frames, CancellationToken token)
    {
        if (shape is Shape.Batch)
        {
            await transport.SendAsyncCore(frames, token);
        }
        else
        {
            // Through SendAsyncCore, so a token cancelled at the call reaches the transport and not the send lock.
            await transport.SendAsyncCore(new byte[shape is Shape.Fragmented ? 100_000 : 31_000], token);
        }
    }

    private static void Drain(Socket peer)
    {
        byte[] buffer = new byte[65_536];
        while (peer.Receive(buffer) > 0)
        {
        }
    }

    private sealed class Extractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
