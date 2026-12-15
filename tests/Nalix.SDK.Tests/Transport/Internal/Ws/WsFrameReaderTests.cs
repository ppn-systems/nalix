// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net.Sockets;
using System.Net;
using System.Reflection;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Codec.Transforms;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;
using Nalix.Environment.Sequencing;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport.Internal.Ws;

public sealed class WsFrameReaderTests
{
    [Fact]
    public void Ctor_WhenConstructed_DoesNotHoldFragmentAssembler()
    {
        // WebSocket framing is native: the server never sends Nalix fragment chunks over WebSocket,
        // so the reader must not allocate a per-session FragmentAssembler (see WsFrameReader.PROCESS_FRAME).
        Type wsReaderType = typeof(TcpSession).Assembly.GetType("Nalix.SDK.Transport.Internal.Ws.WsFrameReader")!;
        Type stateType = typeof(TcpSession).Assembly.GetType("Nalix.SDK.Transport.SessionState")!;
        object state = Activator.CreateInstance(stateType)!;

        ConstructorInfo ctor = wsReaderType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)[0];
        Func<System.Net.WebSockets.ClientWebSocket> wsProvider = () => null!;
        Action<IBufferLease> onMsg = _ => { };
        Action<Exception, System.Net.WebSockets.ClientWebSocket?> onDisc = (_, _) => { };
        using IDisposable reader = (IDisposable)ctor.Invoke([wsProvider, new TransportOptions(), state, new WebSocketTransportOptions(), onMsg, onDisc]);

        Assert.Null(wsReaderType.GetField("_assembler", BindingFlags.Instance | BindingFlags.NonPublic));

        reader.Dispose();
        reader.Dispose(); // idempotent
    }

    [Fact]
    public async Task ReceiveLoopAsync_MultiFragmentLargeFrame_AssemblesIntoBufferLeaseWithoutMemoryStream()
    {
        using System.Net.Sockets.TcpListener listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        byte[] expectedPayload = new byte[12_000];
        for (int i = 12; i < expectedPayload.Length; i++)
        {
            expectedPayload[i] = (byte)((i * 7) & 0xFF);
        }

        Task serverTask = Task.Run(async () =>
        {
            using System.Net.Sockets.TcpClient tcpClient = await listener.AcceptTcpClientAsync();
            using System.Net.Sockets.NetworkStream stream = tcpClient.GetStream();
            await CompleteWebSocketHandshakeAsync(stream);

            // Fragment 1: FIN=0, Binary (0x02), 5000 bytes
            await SendServerWebSocketFrameAsync(stream, fin: false, opcode: 0x02, expectedPayload.AsMemory(0, 5000));
            // Fragment 2: FIN=1, Continuation (0x00), 7000 bytes
            await SendServerWebSocketFrameAsync(stream, fin: true, opcode: 0x00, expectedPayload.AsMemory(5000));
            // Close cleanly
            await SendServerWebSocketFrameAsync(stream, fin: true, opcode: 0x08, new byte[] { 0x03, 0xE8 });
        }, TestContext.Current.CancellationToken);

        using System.Net.WebSockets.ClientWebSocket ws = new System.Net.WebSockets.ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), TestContext.Current.CancellationToken);

        Type wsReaderType = typeof(WebSocketSession).Assembly.GetType("Nalix.SDK.Transport.Internal.Ws.WsFrameReader", throwOnError: true)!;
        ConstructorInfo ctor = wsReaderType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)[0];

        TaskCompletionSource<byte[]> receivedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Exception> disconnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Func<System.Net.WebSockets.ClientWebSocket?> wsProvider = () => ws;
        SessionState state = new();
        Action<IBufferLease> onMsg = lease => { receivedTcs.TrySetResult(lease.Span.ToArray()); };
        Action<Exception, System.Net.WebSockets.ClientWebSocket?> onDisc = (ex, _) => { disconnectedTcs.TrySetResult(ex); };

        using IDisposable reader = (IDisposable)ctor.Invoke([wsProvider, new TransportOptions(), state, new WebSocketTransportOptions(), onMsg, onDisc]);
        MethodInfo loopMethod = wsReaderType.GetMethod("ReceiveLoopAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        await ((Task)loopMethod.Invoke(reader, [TestContext.Current.CancellationToken])!).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        byte[] actual = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(expectedPayload, actual);
        _ = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReceiveLoopAsync_MidFragmentClose_ReportsWebSocketExceptionWithCloseStatus()
    {
        using System.Net.Sockets.TcpListener listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using System.Net.Sockets.TcpClient tcpClient = await listener.AcceptTcpClientAsync();
            using System.Net.Sockets.NetworkStream stream = tcpClient.GetStream();
            await CompleteWebSocketHandshakeAsync(stream);

            // Send first non-final fragment then close before finishing the message.
            byte[] part = new byte[128];
            await SendServerWebSocketFrameAsync(stream, fin: false, opcode: 0x02, part);
            await SendServerWebSocketFrameAsync(stream, fin: true, opcode: 0x08, new byte[] { 0x03, 0xE9 }); // 1001 GoingAway
        }, TestContext.Current.CancellationToken);

        using System.Net.WebSockets.ClientWebSocket ws = new System.Net.WebSockets.ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), TestContext.Current.CancellationToken);

        Type wsReaderType = typeof(WebSocketSession).Assembly.GetType("Nalix.SDK.Transport.Internal.Ws.WsFrameReader", throwOnError: true)!;
        ConstructorInfo ctor = wsReaderType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)[0];

        TaskCompletionSource<Exception> errorTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<System.Net.WebSockets.ClientWebSocket?> wsProvider = () => ws;
        Action<IBufferLease> onMsg = _ => { };
        Action<Exception, System.Net.WebSockets.ClientWebSocket?> onDisc = (ex, _) => { errorTcs.TrySetResult(ex); };

        using IDisposable reader = (IDisposable)ctor.Invoke([wsProvider, new TransportOptions(), new SessionState(), new WebSocketTransportOptions(), onMsg, onDisc]);
        MethodInfo loopMethod = wsReaderType.GetMethod("ReceiveLoopAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        await ((Task)loopMethod.Invoke(reader, [TestContext.Current.CancellationToken])!).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Exception captured = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        System.Net.WebSockets.WebSocketException wsEx = Assert.IsType<System.Net.WebSockets.WebSocketException>(captured);
        Assert.Equal(System.Net.WebSockets.WebSocketError.ConnectionClosedPrematurely, wsEx.WebSocketErrorCode);
    }

    private static async Task CompleteWebSocketHandshakeAsync(System.Net.Sockets.NetworkStream stream)
    {
        byte[] buffer = new byte[4096];
        int total = 0;
        string requestText = string.Empty;
        while (!requestText.Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total));
            if (n == 0)
            {
                throw new InvalidOperationException("Unexpected EOF during WS upgrade.");
            }
            total += n;
            requestText = System.Text.Encoding.ASCII.GetString(buffer, 0, total);
        }

        const string KeyPrefix = "Sec-WebSocket-Key:";
        string key = string.Empty;
        foreach (string line in requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                key = line[KeyPrefix.Length..].Trim();
                break;
            }
        }

        byte[] hash = System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
        string accept = Convert.ToBase64String(hash);
        string response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response));
        await stream.FlushAsync();
    }

    private static async Task SendServerWebSocketFrameAsync(
        System.Net.Sockets.NetworkStream stream,
        bool fin,
        byte opcode,
        ReadOnlyMemory<byte> payload)
    {
        byte b0 = (byte)((fin ? 0x80 : 0x00) | (opcode & 0x0F));
        byte[] header;
        if (payload.Length < 126)
        {
            header = [b0, (byte)payload.Length];
        }
        else if (payload.Length <= ushort.MaxValue)
        {
            header = new byte[4];
            header[0] = b0;
            header[1] = 126;
            global::System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2, 2), (ushort)payload.Length);
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        await stream.WriteAsync(header);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload);
        }
        await stream.FlushAsync();
    }
}
