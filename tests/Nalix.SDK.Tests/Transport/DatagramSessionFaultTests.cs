// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Codec.Security.Datagram;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;

namespace Nalix.SDK.Tests.Transport;

/// <summary>What a datagram session does with its messages and its connection when the application's handlers throw.</summary>
public sealed class DatagramSessionFaultTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    public enum Caller
    {
        ReceiveLoop,
        Timer
    }

    [Theory]
    [InlineData(Caller.ReceiveLoop, false)]
    [InlineData(Caller.ReceiveLoop, true)]
    [InlineData(Caller.Timer, false)]
    [InlineData(Caller.Timer, true)]
    public async Task OnError_WhenItsHandlerThrows_ReleasesEveryMessageAndEndsTheSessionOnce(Caller caller, bool serverCloses)
    {
        using FakeStreamSession stream = new();
        using DatagramSession session = new(stream);
        Open(session);
        int delivered = 0;
        int disconnects = 0;
        TaskCompletionSource<Exception> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnMessageReceived += (_, _) =>
        {
            delivered++;
            throw new InvalidOperationException("The message handler failed.");
        };
        session.OnError += static (_, _) => throw new InvalidOperationException("The OnError handler failed.");
        session.OnDisconnected += (_, error) =>
        {
            _ = Interlocked.Increment(ref disconnects);
            _ = disconnected.TrySetResult(error);
        };
        BufferLease[] leases = [Deliver(session), Deliver(session), Deliver(session)];
        NetworkException close = new("The server closed.");
        if (serverCloses)
        {
            Field("_closeError").SetValue(session, close);
        }

        Exception? escaped = Record.Exception(() => Call(session, caller == Caller.Timer ? "OnTimer" : "DispatchDeliveries"));

        Assert.Null(escaped);
        Assert.Equal(1, delivered);
        Assert.All(leases, AssertReleasedOnce);
        Assert.Empty(Messages(session, "_deliveries"));
        Assert.Empty(Messages(session, "_dispatching"));
        Exception reason = (await disconnected.Task.WaitAsync(s_timeout, TestContext.Current.CancellationToken)).InnerException!;
        Assert.Equal(serverCloses ? close.Message : "The OnError handler failed.", reason.Message);
        await session.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref disconnects));
    }

    [Fact]
    public async Task DispatchDeliveries_WhenMessagesArriveBeforeTheTeardownRuns_ReleasesThemUndelivered()
    {
        using FakeStreamSession stream = new();
        using DatagramSession session = new(stream);
        Open(session);
        int delivered = 0;
        List<BufferLease> leases = [];
        session.OnMessageReceived += (_, _) =>
        {
            delivered++;
            throw new InvalidOperationException("The message handler failed.");
        };
        session.OnError += (_, _) =>
        {
            // The other caller finds this one dispatching and leaves the message to it: the next batch.
            leases.Add(Deliver(session));
            Assert.True(Task.Run(() => Call(session, "DispatchDeliveries")).Wait(s_timeout));
            throw new InvalidOperationException("The OnError handler failed.");
        };
        leases.Add(Deliver(session));

        Exception? escaped = Record.Exception(() => Call(session, "DispatchDeliveries"));
        await session.DisposeAsync();

        Assert.Null(escaped);
        Assert.Equal(1, delivered);
        Assert.Equal(2, leases.Count);
        Assert.All(leases, AssertReleasedOnce);
    }

    [Fact]
    public async Task ReceiveLoop_WhenTheOnErrorHandlerThrows_EndsTheSessionWithTheSocketsError()
    {
        using FakeStreamSession stream = new();
        using DatagramSession session = new(stream);
        Open(session);
        Exception? reason = null;
        int disconnects = 0;
        session.OnError += static (_, _) => throw new InvalidOperationException("The OnError handler failed.");
        session.OnDisconnected += (_, error) =>
        {
            disconnects++;
            reason = error.InnerException;
        };

        // A quiet socket with a receive timeout: the blocked receive ends with an error nobody asked for.
        using Socket quiet = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 50 };
        quiet.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Task loop = Task.Run(() => Call(session, "ReceiveLoop", quiet, CancellationToken.None), TestContext.Current.CancellationToken);

        TargetInvocationException thrown = await Assert.ThrowsAsync<TargetInvocationException>(
            () => loop.WaitAsync(s_timeout, TestContext.Current.CancellationToken));
        Assert.Equal("The OnError handler failed.", thrown.InnerException!.Message);
        Assert.Equal(1, disconnects);
        _ = Assert.IsType<SocketException>(reason);
        Assert.False(session.IsConnected);
    }

    // What ConnectAsync leaves behind, without a server: a socket, an engine and the established signal.
    private static void Open(DatagramSession session)
    {
#pragma warning disable CA2000 // The session disposes both when it is torn down.
        Field("_socket").SetValue(session, new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp));
        DatagramEngineOptions options = new();
        Field("_engine").SetValue(session, new DatagramEngine(
            options, new DatagramPeerLimits(options.ReceiveBufferBytes, options.ChannelReceiveBufferBytes),
            ChaCha20Poly1305DatagramProtection.Create(default, 42, new byte[DatagramKeySchedule.TicketNonceSize], isServer: false),
            42, isServer: false, new NoOutput(), DatagramEngine.NowMicros()));
#pragma warning restore CA2000
        TaskCompletionSource established = new();
        established.SetResult();
        Field("_established").SetValue(session, established);
    }

    private static FieldInfo Field(string name) => typeof(DatagramSession).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Call(DatagramSession session, string method, params object[] arguments)
        => typeof(DatagramSession).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, arguments);

    private static List<(BufferLease Message, DeliveryMethod Method, byte Channel)> Messages(DatagramSession session, string field)
        => (List<(BufferLease Message, DeliveryMethod Method, byte Channel)>)Field(field).GetValue(session)!;

    /// <summary>Queues a plain frame as if the engine had delivered it. The test keeps a reference of its own.</summary>
    private static BufferLease Deliver(DatagramSession session)
    {
        BufferLease lease = BufferLease.CopyFrom(new byte[20]);
        lease.Retain();
        lock ((Lock)Field("_engineLock").GetValue(session)!)
        {
            Messages(session, "_deliveries").Add((lease, DeliveryMethod.ReliableOrdered, 0));
        }

        return lease;
    }

    private static void AssertReleasedOnce(BufferLease lease)
    {
        FieldInfo references = typeof(BufferLease).GetField("_refCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(1, references.GetValue(lease));
        lease.Dispose();
    }

    private sealed class NoOutput : IDatagramEngineHandler
    {
        public void OnMessage(BufferLease message, DeliveryMethod method, byte channel) => message.Dispose();

        public void OnClosed(DatagramCloseCode code, ulong applicationCode, string reason, bool remote)
        {
        }
    }
}
