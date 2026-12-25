// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.SDK.Transport;

namespace Nalix.SDK.Tests.TestSupport;

/// <summary>
/// The other end of a TCP session over loopback: it reads whole frames, and only when the test lets it. Its receive
/// window is small, so that a peer which stops reading blocks the sender soon.
/// </summary>
internal sealed class FramePeer : IDisposable
{
    internal const int BufferSize = 4096;

    private readonly Socket _listener;
    private readonly List<Socket> _accepted = [];

    public FramePeer()
    {
        _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = BufferSize };
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _listener.Listen();
    }

    public ushort Port => (ushort)((IPEndPoint)_listener.LocalEndPoint!).Port;

    public async Task<Socket> AcceptAsync(CancellationToken ct)
    {
        Socket socket = await _listener.AcceptAsync(ct).ConfigureAwait(false);
        _accepted.Add(socket);
        return socket;
    }

    /// <summary>A connected pair: the sender's socket and the peer's.</summary>
    public async Task<(Socket Client, Socket Server)> ConnectAsync(CancellationToken ct)
    {
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendBufferSize = BufferSize };
        _accepted.Add(client);
        Task<Socket> accept = this.AcceptAsync(ct);
        await client.ConnectAsync(_listener.LocalEndPoint!, ct).ConfigureAwait(false);
        return (client, await accept.ConfigureAwait(false));
    }

    /// <summary>The next frame without its length prefix, or <see langword="null"/> at the end of the stream.</summary>
    public static async Task<byte[]?> ReadFrameAsync(Socket socket, CancellationToken ct)
    {
        byte[] prefix = new byte[TcpSession.HeaderSize];
        if (!await FILL_ASYNC(socket, prefix, ct).ConfigureAwait(false))
        {
            return null;
        }

        byte[] frame = new byte[BinaryPrimitives.ReadUInt16LittleEndian(prefix) - TcpSession.HeaderSize];
        return await FILL_ASYNC(socket, frame, ct).ConfigureAwait(false) ? frame : null;
    }

    public void Dispose()
    {
        foreach (Socket socket in _accepted)
        {
            socket.Dispose();
        }

        _listener.Dispose();
    }

    private static async Task<bool> FILL_ASYNC(Socket socket, Memory<byte> buffer, CancellationToken ct)
    {
        while (!buffer.IsEmpty)
        {
            int read = await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            buffer = buffer[read..];
        }

        return true;
    }
}
