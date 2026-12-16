// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Transport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

/// <summary>
/// Regression: an inline frame processor that closed its connection (for example <c>Disconnect</c> after too many
/// malformed frames) ran <c>Dispose</c> on the receive loop itself, which returned the pooled socket instance to the pool
/// before the loop resumed. The loop then went on parsing and wrote a negative buffered length into the reset instance,
/// so the next connection that rented it failed on its first receive and was closed at once.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SocketConnectionInlineCloseTests : IDisposable
{
    private static readonly FieldInfo s_bufferDataLengthField =
        typeof(SocketConnection).GetField("_bufferDataLength", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly List<IDisposable> _resources = [];

    public void Dispose()
    {
        for (int i = _resources.Count - 1; i >= 0; i--)
        {
            try { _resources[i].Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    [Theory]
    [InlineData(TransportFraming.UInt16LengthPrefixed)]
    [InlineData(TransportFraming.VarIntLengthPrefixed)]
    public async Task ReceiveLoop_WhenInlineProcessorClosesConnection_LeavesPooledInstanceCleanForNextConnection(TransportFraming framing)
    {
        (Socket firstClient, Socket firstServer) = this.CreatePair();
        (Socket nextClient, Socket nextServer) = this.CreatePair();

        Connection first = new(firstServer, new DummyOpCodeExtractor());
        _resources.Add(first);
        SocketConnection firstSocket = GetSocketConnection(first);

        Connection? next = null;
        InlineProcessor closer = new(args =>
        {
            // Closing from the processor runs Dispose on the receive loop; the instance goes back to the pool here.
            args.Connection.Disconnect();

            // A connection accepted right after the close usually rents the instance the loop is still running on.
            next = new Connection(nextServer, new DummyOpCodeExtractor());
        });
        first.MessageProcessing += closer.ProcessFrame;

        first.Transport.UseFraming(framing);
        first.Transport.BeginReceive();
        Task firstLoop = ((IConnection.ISocketTransport)first).ReceiveLoopTask!;

        _ = await firstClient.SendAsync(BuildFrame(framing, 32), SocketFlags.None);
        await firstLoop.WaitAsync(TimeSpan.FromSeconds(10));

        closer.Calls.Should().Be(1);
        next.Should().NotBeNull();
        _resources.Add(next!);

        ((int)s_bufferDataLengthField.GetValue(firstSocket)!).Should().Be(0,
            "a receive loop whose connection was closed and pooled must not write into the instance afterwards");

        // The next connection must work normally on the reused instance.
        InlineProcessor recorder = new(_ => { });
        int closed = 0;
        next!.MessageProcessing += recorder.ProcessFrame;
        next.ConnectionClosed += (_, _) => Interlocked.Increment(ref closed);
        next.Transport.UseFraming(framing);
        next.Transport.BeginReceive();

        _ = await nextClient.SendAsync(BuildFrame(framing, 32), SocketFlags.None);
        await recorder.Observed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        recorder.Calls.Should().Be(1);
        next.IsDisposed.Should().BeFalse();
        Volatile.Read(ref closed).Should().Be(0);
    }

    private static SocketConnection GetSocketConnection(Connection connection)
    {
        object backing = typeof(Connection).GetField("_backing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        return (SocketConnection)backing.GetType().GetField("Socket", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(backing)!;
    }

    private static byte[] BuildFrame(TransportFraming framing, int payloadLength)
    {
        if (framing == TransportFraming.VarIntLengthPrefixed)
        {
            // payloadLength < 128 fits a single LEB128 byte.
            byte[] varInt = new byte[1 + payloadLength];
            varInt[0] = (byte)payloadLength;
            return varInt;
        }

        byte[] frame = new byte[sizeof(ushort) + payloadLength];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        return frame;
    }

    private (Socket Client, Socket Server) CreatePair()
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(listener);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(client);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);

        Socket server = listener.Accept();
        _resources.Add(server);
        return (client, server);
    }

    private sealed class InlineProcessor(Action<IConnectionEventArgs> onFrame) : IFrameProcessor
    {
        public int Calls;

        public TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SupportsInlineProcessing => true;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            _ = Interlocked.Increment(ref this.Calls);
            onFrame(args);
            _ = this.Observed.TrySetResult();
        }
    }

    private sealed class DummyOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
