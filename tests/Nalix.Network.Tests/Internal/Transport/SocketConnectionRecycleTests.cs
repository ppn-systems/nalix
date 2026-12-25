// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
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
/// <see cref="SocketConnection"/> instances are pooled. A receive loop is a user of its instance: a disposed instance
/// reaches the pool only when its loop has ended, so an old loop never meets the connection that rents it next.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class SocketConnectionRecycleTests
{
    [Fact]
    public async Task ReceiveLoop_WhenItEndsAfterItsConnectionWasDisposed_DoesNotCloseTheNewOwner()
    {
        using SocketPair oldPair = await SocketPair.CreateAsync();
        using SocketPair newPair = await SocketPair.CreateAsync();
        using Connection oldOwner = new(oldPair.Server, new StubOpCodeExtractor());

        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        HeldProcessor held = new(entered, release);
        oldOwner.MessageProcessing += held.ProcessFrame;
        SocketConnection first = SocketOf(oldOwner);
        oldOwner.Transport.BeginReceive();
        Task oldLoop = first.ReceiveLoopTask!;

        byte[] frame = new byte[sizeof(ushort) + 32];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        _ = await oldPair.Client.SendAsync(frame, SocketFlags.None);
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        // The loop is held in the processor of its frame while the connection is disposed.
        int generation = first.Generation;
        oldOwner.Dispose();
        first.Generation.Should().Be(generation, "the loop still uses the instance, so it must not be in its pool");

        using Connection newOwner = new(newPair.Server, new StubOpCodeExtractor());
        int closed = 0;
        newOwner.ConnectionClosed += (_, _) => Interlocked.Increment(ref closed);
        SocketOf(newOwner).Should().NotBeSameAs(first);

        release.Set();
        await oldLoop.WaitAsync(TimeSpan.FromSeconds(10));

        first.Generation.Should().NotBe(generation, "once the loop has ended, the instance goes back to the pool");
        newOwner.IsDisposed.Should().BeFalse();
        Volatile.Read(ref closed).Should().Be(0);
    }

    [Theory]
    [InlineData(TransportFraming.UInt16LengthPrefixed)]
    [InlineData(TransportFraming.VarIntLengthPrefixed)]
    public async Task ReceiveLoop_WhenItsProcessorDetachesAndCloses_KeepsOnlyTheBytesNotHandedOn(TransportFraming framing)
    {
        using SocketPair pair = await SocketPair.CreateAsync();
        using Connection owner = new(pair.Server, new StubOpCodeExtractor());
        owner.Transport.UseFraming(framing);
        SocketConnection transport = SocketOf(owner);
        owner.MessageProcessing += new DetachingProcessor(transport).ProcessFrame;

        // Holds the instance out of its pool, so that StolenData can be read after the loop has ended.
        Invoke(transport, "ENTER_USE");
        try
        {
            // One frame of 32 bytes, followed by five bytes that belong to whoever takes the socket over.
            byte[] header = framing == TransportFraming.VarIntLengthPrefixed ? [32] : [34, 0];
            byte[] rest = [9, 9, 9, 9, 9];
            byte[] sent = [.. header, .. new byte[32], .. rest];

            // Sent before the loop starts, so that one receive takes it all.
            _ = await pair.Client.SendAsync(sent, SocketFlags.None);
            owner.Transport.BeginReceive();
            await transport.ReceiveLoopTask!.WaitAsync(TimeSpan.FromSeconds(10));

            transport.StolenData.Should().Equal(rest);
        }
        finally
        {
            Invoke(transport, "EXIT_USE");
        }
    }

    [Fact]
    public async Task Initialize_UntilTheInstanceGoesToItsPool_HoldsAReceiveBuffer()
    {
        using SocketPair pair = await SocketPair.CreateAsync();
        using Connection owner = new(pair.Server, new StubOpCodeExtractor());
        FieldInfo buffer = typeof(SocketConnection).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!;

        SocketConnection pooled = new();
        buffer.GetValue(pooled).Should().BeNull("a prepared instance serves nobody yet");

        pooled.Initialize(pair.Server, owner);
        buffer.GetValue(pooled).Should().NotBeNull();

        pooled.ResetForPool();
        buffer.GetValue(pooled).Should().BeNull();
    }

    [Fact]
    public async Task Initialize_AfterResetForPool_SeedsLastPingTimeWithTheCurrentTime()
    {
        using SocketPair pair = await SocketPair.CreateAsync();
        using SocketPair recycledPair = await SocketPair.CreateAsync();
        using Connection owner = new(pair.Server, new StubOpCodeExtractor());

        SocketConnection pooled = new();
        pooled.Initialize(pair.Server, owner);
        pooled.ResetForPool();

        long before = Nalix.Environment.Time.Clock.UnixMillisecondsNow();
        pooled.Initialize(recycledPair.Server, owner);

        pooled.LastPingTime.Should().BeGreaterThanOrEqualTo(before, "an idle-timeout check must not see a recycled connection as idle since 1970");
    }

    private sealed class StubOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    private static SocketConnection SocketOf(Connection connection)
    {
        object backing = typeof(Connection).GetField("_backing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        return (SocketConnection)backing.GetType().GetField("Socket")!.GetValue(backing)!;
    }

    private static void Invoke(SocketConnection transport, string method)
        => typeof(SocketConnection).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(transport, null);

    private sealed class DetachingProcessor(SocketConnection transport) : IFrameProcessor
    {
        public bool SupportsInlineProcessing => true;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            _ = transport.Unwrap();
            args.Connection.Dispose();
        }
    }

    private sealed class HeldProcessor(ManualResetEventSlim entered, ManualResetEventSlim release) : IFrameProcessor
    {
        public bool SupportsInlineProcessing => true;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            entered.Set();
            _ = release.Wait(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class SocketPair : IDisposable
    {
        private readonly Socket _listener;

        private SocketPair(Socket listener, Socket client, Socket server)
        {
            _listener = listener;
            this.Client = client;
            this.Server = server;
        }

        public Socket Client { get; }

        public Socket Server { get; }

        public static async Task<SocketPair> CreateAsync()
        {
            Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);

            Task<Socket> accept = listener.AcceptAsync();
            Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync((IPEndPoint)listener.LocalEndPoint!);

            return new SocketPair(listener, client, await accept);
        }

        public void Dispose()
        {
            try { this.Client.Dispose(); } catch (ObjectDisposedException) { }
            try { this.Server.Dispose(); } catch (ObjectDisposedException) { }
            try { _listener.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
