// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Tasks.Sources;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Transport;

namespace Nalix.Network.Benchmarks.Connections;

/// <summary>
/// The receive path of <see cref="WebSocketConnection"/> over loopback, with the stream chain of the WebSocket listener
/// and one cancellation token shared by every connection. A client writes ready-made masked frames on the raw socket,
/// one message or one burst at a time, and waits until the server has handled all of them.
/// Run with <c>--websocket-receive [milliseconds per row]</c>; pin the process to measure one core.
/// </summary>
public static class WebSocketReceiveProbe
{
    private const int Burst = 64;

    public static async Task RunAsync(int milliseconds)
    {
        Nalix.Framework.Memory.Objects.ObjectPoolManager.Configure(new Nalix.Framework.Memory.Objects.ObjectPoolManager());
        Console.WriteLine($"cores={System.Environment.ProcessorCount}");

        // Warm up every path before the first row is measured.
        _ = await MeasureAsync(4, 64, 1, 500).ConfigureAwait(false);
        _ = await MeasureAsync(4, 1024, Burst, 500).ConfigureAwait(false);
        await Task.Delay(500).ConfigureAwait(false);

        double idle = await IdleBytesAsync(1000).ConfigureAwait(false);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"idle B/connection={idle:F0}"));

        foreach (int connections in new[] { 1, 64, 256 })
        {
            foreach (int size in new[] { 64, 1024 })
            {
                foreach (int burst in new[] { 1, Burst })
                {
                    (double rate, double bytes, double reads) = await MeasureAsync(connections, size, burst, milliseconds).ConfigureAwait(false);
                    Console.WriteLine(string.Create(
                        CultureInfo.InvariantCulture, $"row {connections} {size} {burst} msgs/s={rate:F0} B/msg={bytes:F2} reads/msg={reads:F3}"));
                }
            }
        }
    }

    /// <summary>Managed bytes a connection keeps while its read is pending, client socket included.</summary>
    private static async Task<double> IdleBytesAsync(int count)
    {
        using CancellationTokenSource listener = new();
        using Socket accept = Listen();
        Peer[] peers = new Peer[count];
        long before = GC.GetTotalMemory(forceFullCollection: true);
        for (int i = 0; i < count; i++)
        {
            peers[i] = Peer.Create(accept, listener.Token);
        }

        await Task.Delay(500).ConfigureAwait(false);
        long after = GC.GetTotalMemory(forceFullCollection: true);

        await listener.CancelAsync().ConfigureAwait(false);
        foreach (Peer peer in peers)
        {
            peer.Dispose();
        }

        return (after - before) / (double)count;
    }

    private static Socket Listen()
    {
        Socket accept = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        accept.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        accept.Listen(512);
        return accept;
    }

    private static async Task<(double Rate, double Bytes, double Reads)> MeasureAsync(int count, int size, int burst, int milliseconds)
    {
        using CancellationTokenSource listener = new();
        using Socket accept = Listen();

        byte[] frames = Frames(size, burst);
        Peer[] peers = new Peer[count];
        for (int i = 0; i < count; i++)
        {
            peers[i] = Peer.Create(accept, listener.Token);
        }

        bool stop = false;
        async Task DriveAsync(Peer peer)
        {
            while (!Volatile.Read(ref stop))
            {
                await peer.RoundAsync(frames, burst).ConfigureAwait(false);
            }
        }

        Task[] drivers = new Task[count];
        for (int i = 0; i < count; i++)
        {
            drivers[i] = DriveAsync(peers[i]);
        }

        await Task.Delay(milliseconds / 4).ConfigureAwait(false);
        (long messages, long reads) = Totals(peers);
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();

        await Task.Delay(milliseconds).ConfigureAwait(false);

        (long messagesAfter, long readsAfter) = Totals(peers);
        long allocatedAfter = GC.GetTotalAllocatedBytes(precise: true);
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;

        Volatile.Write(ref stop, true);
        await Task.WhenAll(drivers).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        await listener.CancelAsync().ConfigureAwait(false);
        foreach (Peer peer in peers)
        {
            peer.Dispose();
        }

        double handled = messagesAfter - messages;
        return (handled / seconds, (allocatedAfter - allocated) / handled, (readsAfter - reads) / handled);
    }

    private static (long Messages, long Reads) Totals(Peer[] peers)
    {
        long messages = 0;
        long reads = 0;
        foreach (Peer peer in peers)
        {
            messages += peer.Received;
            reads += peer.Reads;
        }

        return (messages, reads);
    }

    /// <summary>Masked binary frames with a zero mask key, so the payload goes on the wire as it is.</summary>
    private static byte[] Frames(int size, int count)
    {
        int header = size < 126 ? 6 : 8;
        byte[] frames = new byte[(header + size) * count];
        for (int i = 0; i < count; i++)
        {
            Span<byte> frame = frames.AsSpan(i * (header + size));
            frame[0] = 0x82;
            if (size < 126)
            {
                frame[1] = (byte)(0x80 | size);
            }
            else
            {
                frame[1] = 0x80 | 126;
                BinaryPrimitives.WriteUInt16BigEndian(frame[2..], (ushort)size);
            }
        }

        return frames;
    }

    private sealed class Peer : IFrameProcessor, IOpCodeExtractor, IValueTaskSource, IDisposable
    {
        private ManualResetValueTaskSourceCore<bool> _round = new() { RunContinuationsAsynchronously = true };
        private Socket _client = null!;
        private CountingStream _counting = null!;
        private WebSocketConnection _connection = null!;
        private long _received;
        private long _expected;

        public long Received => Volatile.Read(ref _received);

        public long Reads => _counting.Reads;

        public bool SupportsInlineProcessing => true;

        public static Peer Create(Socket accept, CancellationToken token)
        {
            Peer peer = new()
            {
                _client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
            };
            peer._client.Connect(accept.LocalEndPoint!);
            Socket server = accept.Accept();
            server.NoDelay = true;

            // The chain of WebSocketListener.HandOverUpgradedSocket, with a counting socket stream.
            peer._counting = new CountingStream(server);
            CoalescingWriteStream stream = new(peer._counting);
            WebSocket webSocket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });

            peer._connection = new WebSocketConnection(webSocket, peer, server.RemoteEndPoint!, timingWheel: null, stream);
            peer._connection.MessageProcessing += peer.ProcessFrame;
            ((IConnection)peer._connection).Transport.BeginReceive(token);
            return peer;
        }

        public ushort Extract(ReadOnlySpan<byte> payload) => 0;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            args.Dispose();
            long received = _received + 1;
            Volatile.Write(ref _received, received);
            if (received == Volatile.Read(ref _expected))
            {
                _round.SetResult(true);
            }
        }

        public async ValueTask RoundAsync(byte[] frames, int messages)
        {
            _round.Reset();
            Volatile.Write(ref _expected, _expected + messages);
            ValueTask handled = new(this, _round.Version);

            int sent = 0;
            while (sent < frames.Length)
            {
                sent += await _client.SendAsync(frames.AsMemory(sent), SocketFlags.None).ConfigureAwait(false);
            }

            await handled.ConfigureAwait(false);
        }

        public void GetResult(short token) => _ = _round.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _round.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _round.OnCompleted(continuation, state, token, flags);

        public void Dispose()
        {
            _client.Dispose();
            _connection.Dispose();
        }
    }

    /// <summary>
    /// Counts the receive calls. It is a <see cref="NetworkStream"/>, so the stream above it still reaches the socket,
    /// as it does under the listener.
    /// </summary>
    private sealed class CountingStream(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        private long _reads;

        public long Reads => Volatile.Read(ref _reads);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Volatile.Write(ref _reads, _reads + 1);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
