// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Environment.Fragments;
using Nalix.Environment.Memory;
using Nalix.Environment.Time;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Time;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

/// <summary>Which frames count as activity, and the time they leave in <c>LastPingTime</c>.</summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class SocketConnectionActivityTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(TransportFraming.UInt16LengthPrefixed)]
    [InlineData(TransportFraming.VarIntLengthPrefixed)]
    public async Task LastPingTime_WhenEveryReceiveCarriesAValidFrame_MovesForward(TransportFraming framing)
    {
        using SemaphoreSlim processed = new(0);
        using InlineProtocol protocol = new(() => processed.Release());
        using ActivityScope scope = new(protocol, framing);

        long sent = 0;

        for (int i = 0; i < 3; i++)
        {
            long before = scope.WaitForTheClockToMove();
            byte[] frame = Frame(framing, new byte[32]);
            sent += frame.Length;
            scope.Send(frame);
            (await processed.WaitAsync(s_timeout)).Should().BeTrue();

            scope.Connection.LastPingTime.Should().BeGreaterThanOrEqualTo(before);
            scope.Connection.BytesReceived.Should().Be(sent);
        }
    }

    [Fact]
    public void LastPingTime_WhenEachFragmentArrives_MovesForward()
    {
        using InlineProtocol protocol = new(static () => { });
        using ActivityScope scope = new(protocol, TransportFraming.UInt16LengthPrefixed);
        scope.Connection.Level = PermissionLevel.ESTABLISHED;

        // The message stays incomplete: the last of the three chunks is never sent.
        for (ushort chunk = 0; chunk < 2; chunk++)
        {
            byte[] payload = new byte[FragmentHeader.WireSize + 4];
            new FragmentHeader(streamId: 1, chunk, totalChunks: 3, isLast: false).WriteTo(payload);

            long before = scope.WaitForTheClockToMove();
            scope.Send(Frame(TransportFraming.UInt16LengthPrefixed, payload));

            SpinWait.SpinUntil(() => scope.Connection.LastPingTime >= before, s_timeout).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(TransportFraming.UInt16LengthPrefixed)]
    [InlineData(TransportFraming.VarIntLengthPrefixed)]
    public async Task LastPingTime_WhenTheFrameIsShorterThanAHeader_DoesNotMove(TransportFraming framing)
    {
        using InlineProtocol protocol = new(static () => { });
        using ActivityScope scope = new(protocol, framing);
        TaskCompletionSource<long> atClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Connection.ConnectionClosed += (_, _) => atClose.TrySetResult(scope.Connection.LastPingTime);
        long initial = scope.Connection.LastPingTime;
        _ = scope.WaitForTheClockToMove();

        // The loop processes what it received before it sees the end of the stream and closes.
        scope.Send(Frame(framing, new byte[3]));
        scope.Client.Shutdown(SocketShutdown.Send);

        (await atClose.Task.WaitAsync(s_timeout)).Should().Be(initial);
    }

    [Theory]
    [InlineData(TransportFraming.UInt16LengthPrefixed)]
    [InlineData(TransportFraming.VarIntLengthPrefixed)]
    public async Task IdleTimeout_WhenInlineHandlersOfOneReceiveAreSlow_DoesNotCloseTheConnection(TransportFraming framing)
    {
        const int IdleMs = 1000;

        using ConfigurationOptionsScope<TimingWheelOptions> options = new();
        options.Options.TickDuration = 50;
        options.Options.HandshakeTimeoutMs = 0;

        using TimingWheel wheel = new();
        wheel.Activate();

        int handled = 0;
        bool closedWhileServing = false;
        Connection? connection = null;
        using ManualResetEventSlim closed = new();
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using InlineProtocol protocol = new(() =>
        {
            // The handler's own duration, 0.6 of the idle limit; it ends early only if the connection is closed.
            closedWhileServing |= closed.Wait(IdleMs * 6 / 10);
            if (++handled == 3)
            {
                done.TrySetResult();
            }
        });
        using ActivityScope scope = new(protocol, framing, wheel);
        connection = scope.Connection;
        connection.ConnectionClosed += (_, _) => closed.Set();
        connection.UpdateIdleTimeout(IdleMs);
        wheel.Register(connection);

        byte[] frame = Frame(framing, new byte[32]);
        scope.Send([.. frame, .. frame, .. frame]);
        await done.Task.WaitAsync(s_timeout);

        closedWhileServing.Should().BeFalse();
        wheel.Unregister(connection);
    }

    private static byte[] Frame(TransportFraming framing, byte[] payload)
    {
        byte[] prefix = new byte[Leb128.MaxByteCount];
        int length = sizeof(ushort);

        if (framing == TransportFraming.VarIntLengthPrefixed)
        {
            length = Leb128.Write(prefix, (uint)payload.Length);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(prefix, (ushort)(payload.Length + sizeof(ushort)));
        }

        return [.. prefix.AsSpan(0, length), .. payload];
    }

    private sealed class ActivityScope : IDisposable
    {
        private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        public ActivityScope(InlineProtocol protocol, TransportFraming framing, TimingWheel? wheel = null)
        {
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen(1);
            this.Client.Connect(_listener.LocalEndPoint!);
            Socket server = _listener.Accept();
            this.Connection = wheel is null
                ? new Connection(server, protocol)
                : new Connection(server, protocol, server.RemoteEndPoint!, wheel);
            this.Connection.AttachProtocol(protocol);

            IConnection.ITransport transport = ((IConnection)this.Connection).Transport;
            if (framing == TransportFraming.VarIntLengthPrefixed)
            {
                transport.UseFraming(framing);
            }

            transport.BeginReceive();
        }

        public Socket Client { get; } = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        public Connection Connection { get; }

        public void Send(byte[] bytes) => this.Client.Send(bytes).Should().Be(bytes.Length);

        /// <summary>Waits until a new reading would differ from the current value, and returns that time.</summary>
        public long WaitForTheClockToMove()
        {
            long start = Clock.UnixMillisecondsNow();
            SpinWait.SpinUntil(() => Clock.UnixMillisecondsNow() >= start + 40, s_timeout).Should().BeTrue();
            return Clock.UnixMillisecondsNow();
        }

        public void Dispose()
        {
            this.Connection.Dispose();
            this.Client.Dispose();
            _listener.Dispose();
        }
    }

    private sealed class InlineProtocol : Network.Protocols.Protocol, IFrameProcessor, IOpCodeExtractor
    {
        private readonly Action _onFrame;

        public InlineProtocol(Action onFrame)
        {
            _onFrame = onFrame;
            this.KeepConnectionOpen = true;
        }

        public override IFrameProcessor FrameProcessor => this;

        public override IOpCodeExtractor OpCodeExtractor => this;

        public bool SupportsInlineProcessing => true;

        public ushort Extract(ReadOnlySpan<byte> payload) => 0;

        public void ProcessFrame(object? sender, IConnectionEventArgs args) => _onFrame();

        public override void ProcessMessage(object? sender, IConnectionEventArgs args)
        {
        }
    }
}
