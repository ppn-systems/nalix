// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Benchmarks;

/// <summary>
/// The receiving side of <c>StreamAsync</c> and <c>RequestWithStreamAsync</c>, on a session that only raises its event: no socket. Every thread has a
/// session of its own, and everything an operation waits for is already there, so none of them hops to another thread.
/// </summary>
internal static class StreamBenchmarks
{
    private static readonly int[] s_open = [1, 16, 64];

    internal static void Run()
    {
        foreach (int threads in new[] { 1, 4 })
        {
            OtherFrame(threads);
            Chunk(threads);
            Whole(threads);
            Parts(threads);
        }
    }

    /// <summary>A reply for somebody else's request arrives while N streams wait for their first chunk.</summary>
    private static void OtherFrame(int threads)
    {
        foreach (int open in s_open)
        {
            Measure.Row($"stream frame for somebody else, open={open}", threads, thread =>
            {
                RaisingSession session = new();
                _ = Open(session, open);
                BufferLease frame = Frame(new Control(), 50_000);
                return () => session.Raise(frame);
            });
        }
    }

    /// <summary>A chunk for one of N open streams of the same type, taken by its reader.</summary>
    private static void Chunk(int threads)
    {
        foreach (int open in s_open)
        {
            Measure.Row($"stream chunk, open={open}", threads, thread =>
            {
                RaisingSession session = new();
                List<(IAsyncEnumerator<BenchmarkChunk> Stream, Task<bool> First)> streams = Open(session, open);
                int target = open / 2;
                BufferLease frame = Frame(new BenchmarkChunk(), (ushort)(target + 1));

                // The first chunk wakes the reader on another thread; from then on it reads what is already there.
                session.Raise(frame);
                _ = streams[target].First.GetAwaiter().GetResult();
                IAsyncEnumerator<BenchmarkChunk> stream = streams[target].Stream;
                stream.Current.Dispose();

                return () =>
                {
                    session.Raise(frame);
                    Take(stream.MoveNextAsync(), expected: true);
                    stream.Current.Dispose();
                };
            });
        }
    }

    /// <summary>One whole stream: the request, its single chunk and the end; and the same through a helper.</summary>
    private static void Whole(int threads)
    {
        Measure.Row("stream request to end, one chunk", threads, _ =>
        {
            RaisingSession session = new();
            BenchmarkStreamRequest request = Request(1);
            BufferLease frame = Frame(new BenchmarkChunk { IsEndOfStream = true }, 1);
            session.Sent = () => session.Raise(frame);

            return () =>
            {
                IAsyncEnumerator<BenchmarkChunk> stream = session.StreamAsync<BenchmarkChunk>(request).GetAsyncEnumerator();
                Take(stream.MoveNextAsync(), expected: true);
                stream.Current.Dispose();
                Take(stream.MoveNextAsync(), expected: false);
                stream.DisposeAsync().AsTask().GetAwaiter().GetResult();
            };
        });

        Measure.Row("stream CollectStreamAsync, one chunk", threads, _ =>
        {
            RaisingSession session = new();
            BufferLease frame = Frame(new BenchmarkChunk { IsEndOfStream = true }, 1);
            session.Sent = () => session.Raise(frame);
            Func<IPacket> request = static () => Request(1);

            return () =>
            {
                Task<List<BenchmarkChunk>> items = session.CollectStreamAsync<BenchmarkChunk>(request);
                if (!items.IsCompletedSuccessfully)
                {
                    throw new InvalidOperationException("The stream was expected to complete at once.");
                }

                items.Result[0].Dispose();
            };
        });
    }

    /// <summary>
    /// <c>RequestWithStreamAsync</c>: a frame for somebody else and an item, with N calls under way, and one whole call. The
    /// filter refuses the item, so that the calls hold nothing however long the row runs.
    /// </summary>
    private static void Parts(int threads)
    {
        foreach (int open in s_open)
        {
            foreach ((string name, IPacket packet, ushort sequence) in new (string, IPacket, ushort)[]
            {
                ("frame for somebody else", new Control(), 50_000),
                ("item", new BenchmarkChunk(), (ushort)((open / 2) + 1)),
            })
            {
                Measure.Row($"stream parts {name}, open={open}", threads, thread =>
                {
                    RaisingSession session = new();
                    for (int i = 0; i < open; i++)
                    {
                        // A day: the calls stay under way until the process ends.
                        _ = session.RequestWithStreamAsync<BenchmarkHeader, BenchmarkChunk>(
                            Request((ushort)(i + 1)), static _ => false, timeoutMs: 86_400_000);
                    }

                    BufferLease frame = Frame(packet, sequence);
                    return () => session.Raise(frame);
                });
            }
        }

        Measure.Row("stream parts request to end, one item", threads, _ =>
        {
            RaisingSession session = new();
            BenchmarkStreamRequest request = Request(1);
            BufferLease header = Frame(new BenchmarkHeader(), 1);
            BufferLease item = Frame(new BenchmarkChunk { IsEndOfStream = true }, 1);
            session.Sent = () =>
            {
                session.Raise(header);
                session.Raise(item);
            };

            return () =>
            {
                Task<(BenchmarkHeader Header, List<BenchmarkChunk> Items1)> call =
                    session.RequestWithStreamAsync<BenchmarkHeader, BenchmarkChunk>(request, static _ => true);
                if (!call.IsCompletedSuccessfully)
                {
                    throw new InvalidOperationException("The call was expected to complete at once.");
                }

                call.Result.Header.Dispose();
                call.Result.Items1[0].Dispose();
            };
        });
    }

    private static List<(IAsyncEnumerator<BenchmarkChunk> Stream, Task<bool> First)> Open(RaisingSession session, int count)
    {
        List<(IAsyncEnumerator<BenchmarkChunk>, Task<bool>)> streams = new(count);
        for (int i = 0; i < count; i++)
        {
            IAsyncEnumerator<BenchmarkChunk> stream = session.StreamAsync<BenchmarkChunk>(Request((ushort)(i + 1))).GetAsyncEnumerator();
            streams.Add((stream, stream.MoveNextAsync().AsTask()));
        }

        return streams;
    }

    private static void Take(ValueTask<bool> next, bool expected)
    {
        if (next.IsCompletedSuccessfully && next.Result == expected)
        {
            return;
        }

        throw new InvalidOperationException("The stream was expected to have its next step ready.");
    }

    private static BenchmarkStreamRequest Request(ushort sequence)
    {
        BenchmarkStreamRequest request = new();
        request.Header = request.Header with { SequenceId = sequence };
        return request;
    }

    private static BufferLease Frame(IPacket packet, ushort sequence)
    {
        byte[] frame = packet.Serialize();
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan((int)PacketHeaderOffset.SequenceId), sequence);
        return BufferLease.CopyFrom(frame);
    }

    private sealed class RaisingSession : TransportSession
    {
        public override TransportOptions Options { get; } = new();

        public override bool IsConnected => true;

        /// <summary>Runs inside every send: where the reply of a whole stream comes from.</summary>
        internal Action? Sent { get; set; }

        public override event EventHandler? OnConnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnDisconnected;

        public override event EventHandler<IBufferLease>? OnMessageReceived;

        public override event EventHandler<Exception>? OnError
        {
            add { }
            remove { }
        }

        internal void Raise(IBufferLease frame) => this.OnMessageReceived?.Invoke(this, frame);

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;

        public override Task DisconnectAsync()
        {
            this.OnDisconnected?.Invoke(this, new InvalidOperationException("disconnect"));
            return Task.CompletedTask;
        }

        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            this.Sent?.Invoke();
            return Task.CompletedTask;
        }

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override void ResetSequenceCounters()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}

/// <summary>The request that opens a benchmarked stream.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BenchmarkStreamRequest : PacketBase<BenchmarkStreamRequest>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => 0x7B01;
}

/// <summary>The packet in front of the items of a benchmarked <c>RequestWithStreamAsync</c>.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BenchmarkHeader : PacketBase<BenchmarkHeader>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => 0x7B03;
}

/// <summary>One chunk of a benchmarked stream.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BenchmarkChunk : PacketBase<BenchmarkChunk>, IPacketStaticOpcode, IPacketStreamable
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => 0x7B02;

    /// <inheritdoc/>
    [SerializeOrder(0)]
    public bool IsEndOfStream { get; set; }
}
