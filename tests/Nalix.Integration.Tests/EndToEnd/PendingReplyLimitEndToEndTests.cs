// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Configuration;
using Nalix.Framework.Memory.Buffers;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Options;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Routing;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Tests.Shared;
using Xunit;

namespace Nalix.Integration.Tests.EndToEnd;

/// <summary>The limit for pending sends on the replies of a real server, over TCP and over WebSocket.</summary>
[Collection(TestCollections.BufferPool)]
public sealed class PendingReplyLimitEndToEndTests : IDisposable
{
    private const string Host = "127.0.0.1";

    // BufferPoolManager takes a return for a double one, and does not count it, when another pooled buffer has the same
    // identity hash. A lease that is really kept back shows up many times over: one per waiting request.
    private const int UncountedReturns = 2;
    private const string WebSocketPath = "/ws/";
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(30);

    private readonly NetworkConfigSnapshot _configSnapshot = new();
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly ConcurrentQueue<string> _limitWarnings = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly BufferPoolManager _buffers = new();
    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"nalix-pending-{Guid.NewGuid():N}.private");

    private PacketDispatchOptions<IPacket>? _dispatch;
    private int _hookCalls;

    public PendingReplyLimitEndToEndTests()
    {
        File.WriteAllText(_certificatePath, "0000000000000000000000000000000000000000000000000000000000000001");
        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Host = Host;

        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        _subscriptions.Add(Nalix.Network.DiagnosticsEvents.Source.Subscribe(new Observer(this)));
        _subscriptions.Add(Nalix.Runtime.DiagnosticsEvents.Source.Subscribe(new Observer(this)));
    }

    public void Dispose()
    {
        foreach (IDisposable subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _configSnapshot.Dispose();
        File.Delete(_certificatePath);
        TestInstances.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replies_WhenTheClientDoesNotRead_CloseTheConnectionAtTheLimit(bool webSocket)
    {
        const int Limit = 64;
        SetLimit(Limit);
        PendingReplyProbe probe = PendingReplyHandlers.Probe = new() { ReplyText = new string('x', 32_000) };
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await this.StartServerAsync(typeof(PendingReplyHandlers), webSocket, port);
        long outstanding = this.Outstanding();

        using (CancellationTokenSource deadline = new(s_deadline))
        {
            Task sending = webSocket ? SendWithoutReadingOverWebSocketAsync(port, probe, deadline.Token)
                : SendWithoutReadingOverTcpAsync(port, probe, deadline.Token);
            await probe.Closed.WaitAsync(s_deadline);
            await sending.WaitAsync(s_deadline);
        }

        await WaitUntilAsync(() => probe.Pending == 0 && this.Outstanding() <= outstanding + UncountedReturns);
        // The limit, the one being written and one for each thread that comes at the same moment.
        Assert.InRange(probe.Most, Limit + 1, Limit + 1 + (2 * System.Environment.ProcessorCount));
        Assert.Single(_limitWarnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replies_WhenTheClientReadsABurstLargerThanTheLimit_AllArrive(bool webSocket)
    {
        const int Limit = 256;
        const int Requests = 400;
        SetLimit(Limit);
        PendingReplyProbe probe = PendingReplyHandlers.Probe = new();
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await this.StartServerAsync(typeof(PendingReplyHandlers), webSocket, port);
        await using TransportSession client = await ConnectAsync(webSocket, port);
        TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentDictionary<int, bool> answered = new();
        using IDisposable replies = client.On<EchoPacket>(reply =>
        {
            answered[reply.Sequence] = true;
            if (answered.Count == Requests)
            {
                _ = all.TrySetResult();
            }
        });

        for (int i = 0; i < Requests; i++)
        {
            await client.SendAsync(new EchoPacket { Sequence = i }, encrypt: false).WaitAsync(s_deadline);
        }

        await all.Task.WaitAsync(s_deadline);
        Assert.False((await probe.Connected).IsDisposed);
        Assert.Empty(_limitWarnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replies_WhenAnEncryptedConnectionClosesWhileTheyWait_EndQuietly(bool webSocket)
    {
        const int Requests = 20;
        PendingReplyProbe probe = PendingReplyHandlers.Probe = new();
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await this.StartServerAsync(typeof(SealedPendingReplyHandlers), webSocket, port);
        long outstanding = this.Outstanding();

        await using (TransportSession client = await ConnectAsync(webSocket, port))
        {
            await client.HandshakeAsync().AsTask().WaitAsync(s_deadline);
            _ = await client.RequestAsync<EchoPacket>(new EchoPacket(), RequestOptions.Default.WithTimeout(5_000).WithEncrypt())
                .AsTask().WaitAsync(s_deadline);
            IConnection connection = await probe.Connected.WaitAsync(s_deadline);
            await WaitUntilAsync(() => probe.Pending == 0);
            IAsyncDisposable held = await connection.Transport.AcquireSendLockAsync().AsTask().WaitAsync(s_deadline);

            for (int i = 0; i < Requests; i++)
            {
                await client.SendAsync(new EchoPacket { Sequence = i }, encrypt: true).WaitAsync(s_deadline);
            }

            await WaitUntilAsync(() => probe.Pending == Requests);
            connection.Disconnect("Test closes while replies wait.");
            await held.DisposeAsync();
            await WaitUntilAsync(() => probe.Pending == 0);
        }

        await WaitUntilAsync(() => this.Outstanding() <= outstanding + UncountedReturns);
        Assert.Empty(_errors);
        Assert.Equal(0, _dispatch!.CaptureStatistics().HandlerErrors);
        Assert.Equal(0, Volatile.Read(ref _hookCalls));
    }

    private static void SetLimit(int limit)
    {
        ConfigurationManager.Instance.Get<NetworkSocketOptions>().MaxPendingSends = limit;
        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().MaxPendingSends = limit;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed < s_deadline, "The condition did not come true in time.");
            await Task.Delay(10);
        }
    }

    private static async Task<TransportSession> ConnectAsync(bool webSocket, ushort port)
    {
        TransportOptions options = new() { Address = Host, Port = port };
        TransportSession client = webSocket
            ? new WebSocketSession(options, new WebSocketTransportOptions { Path = WebSocketPath })
            : new TcpSession(options);
        await client.ConnectAsync().WaitAsync(s_deadline);
        return client;
    }

    private static byte[] Request() => new EchoPacket { Text = "request" }.Serialize();

    // Requests one after the other, nothing read, until the server has closed the connection.
    private static async Task SendWithoutReadingOverTcpAsync(ushort port, PendingReplyProbe probe, CancellationToken cancellationToken)
    {
        byte[] packet = Request();
        byte[] frame = new byte[sizeof(ushort) + packet.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        packet.CopyTo(frame, sizeof(ushort));

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cancellationToken);
        try
        {
            while (!probe.Closed.IsCompleted)
            {
                _ = await client.SendAsync(frame, cancellationToken);
            }
        }
        catch (SocketException)
        {
        }

        // The socket stays open: it is the server that closes.
        await probe.Closed.WaitAsync(cancellationToken);
    }

    private static async Task SendWithoutReadingOverWebSocketAsync(ushort port, PendingReplyProbe probe, CancellationToken cancellationToken)
    {
        byte[] packet = Request();
        using ClientWebSocket client = new();
        await client.ConnectAsync(new Uri($"ws://{Host}:{port}{WebSocketPath}"), cancellationToken);
        try
        {
            while (!probe.Closed.IsCompleted)
            {
                await client.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
            }
        }
        catch (WebSocketException)
        {
        }

        await probe.Closed.WaitAsync(cancellationToken);
    }

    private async Task<NetworkApplication> StartServerAsync(Type handlers, bool webSocket, ushort port)
    {
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.UseBufferPoolManager(_buffers);
        _ = builder.UseSecureConnections(_certificatePath);
        _ = builder.ConfigureDispatchOptions(options =>
        {
            _dispatch = options;
            _ = options.WithErrorHandling((_, _) => Interlocked.Increment(ref _hookCalls));
        });
        _ = builder.MapHandlers(handlers);
        if (webSocket)
        {
            _ = builder.MapWebSocket<DefaultProtocol>().OnPort(port).WithPath(WebSocketPath).Bind();
        }
        else
        {
            _ = builder.MapTcp<DefaultProtocol>().OnPort(port).Bind();
        }

        NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(s_deadline);
        return app;
    }

    private long Outstanding()
    {
        using MemoryStream json = new();
        using (Utf8JsonWriter writer = new(json))
        {
            _buffers.WriteReportData(writer);
        }

        using JsonDocument report = JsonDocument.Parse(json.ToArray());
        return report.RootElement.GetProperty("OutstandingCount").GetInt64();
    }

    private sealed class Observer(PendingReplyLimitEndToEndTests test) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == Nalix.Runtime.DiagnosticsEvents.Internal.Error)
            {
                test._errors.Enqueue(value.Value?.ToString() ?? value.Key);
            }
            else if (value.Value is DiagnosticLog { Tag: "NW.ConnectionSendGate:AcquireScopeAsync" } log)
            {
                test._limitWarnings.Enqueue(log.Message);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
