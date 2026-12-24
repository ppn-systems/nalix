// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Benchmarks;

/// <summary>One real <see cref="TcpSession"/> over loopback. Time is wall time per request or per frame.</summary>
/// <remarks>
/// The request and send rows add, after ns and bytes: processor time per request of this process (µs) and the share of
/// sends that found the send lock held.
/// </remarks>
internal static class LoopbackBenchmarks
{
    private const int MeasureMs = 1500;

    /// <summary>As many requests in flight as the row says, each worker sending its next one when the reply is in.</summary>
    internal static async Task RequestsAsync()
    {
        using Server server = Server.Start();

        (int InFlight, bool Try)[] rows = [(1, false), (16, false), (256, false), (4096, false), (1, true), (256, true)];
        foreach ((int inFlight, bool tryRequest) in rows)
        {
            string name = $"loopback{(tryRequest ? " TryRequestAsync" : string.Empty)} in-flight={inFlight}";
            if (Measure.Skips(name))
            {
                continue;
            }

            using TcpSession session = await server.ConnectAsync().ConfigureAwait(false);
            _ = await RunAsync(session, inFlight, tryRequest, 500, null).ConfigureAwait(false);

            TimeSpan processor = Counters.ProcessorTime;
            (long count, double seconds, long bytes) = await RunAsync(session, inFlight, tryRequest, MeasureMs, null).ConfigureAwait(false);
            processor = Counters.ProcessorTime - processor;

            // A run of its own: looking at the lock before every request would be part of the time measured above.
            Probe probe = new(Counters.SendLock(session));
            (long probed, _, _) = await RunAsync(session, inFlight, tryRequest, 500, probe).ConfigureAwait(false);

            Measure.Print(name, inFlight, seconds * 1e9 / count, (double)bytes / count,
                Counters.Format(processor.TotalMicroseconds / count, (double)probe.Held / probed));
        }
    }

    /// <summary>Sends that nothing answers. The request behind the last one ends the run when all of them are with the peer.</summary>
    internal static async Task SendsAsync()
    {
        using Server server = Server.Start();

        foreach (int size in new[] { 64, 8192 })
        {
            foreach (int senders in new[] { 1, 4, 64 })
            {
                await MeasureSendsAsync(server, size, senders, sync: false).ConfigureAwait(false);
            }
        }

        // The synchronous Send(), which blocks its thread.
        foreach (int senders in new[] { 1, 4 })
        {
            await MeasureSendsAsync(server, 64, senders, sync: true).ConfigureAwait(false);
        }
    }

    private static async Task MeasureSendsAsync(Server server, int size, int senders, bool sync)
    {
        string name = string.Create(CultureInfo.InvariantCulture, $"{(sync ? "Send" : "send")} size={size} senders={senders}");
        if (Measure.Skips(name))
        {
            return;
        }

        using TcpSession session = await server.ConnectAsync().ConfigureAwait(false);
        _ = await SendAsync(session, size, senders, sync, 500, null).ConfigureAwait(false);

        TimeSpan processor = Counters.ProcessorTime;
        (long count, double seconds, long bytes) = await SendAsync(session, size, senders, sync, MeasureMs, null).ConfigureAwait(false);
        processor = Counters.ProcessorTime - processor;

        Probe probe = new(Counters.SendLock(session));
        (long probed, _, _) = await SendAsync(session, size, senders, sync, 500, probe).ConfigureAwait(false);

        Measure.Print(name, senders, seconds * 1e9 / count, (double)bytes / count,
            Counters.Format(processor.TotalMicroseconds / count, (double)probe.Held / probed));
    }

    private static async Task<(long Count, double Seconds, long Bytes)> SendAsync(TcpSession session, int size, int senders, bool sync, int milliseconds, Probe? probe)
    {
        // Bytes that do not compress, behind an empty header: the session compresses by default.
        byte[] payload = new byte[size];
        new Random(size).NextBytes(payload.AsSpan(PacketConstants.HeaderSize));
        BinaryPrimitives.WriteUInt16LittleEndian(payload, LoopbackServer.SinkOpCode);

        long total = 0;
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long started = Stopwatch.GetTimestamp();
        long end = started + (Stopwatch.Frequency * milliseconds / 1000);

        async Task WorkAsync()
        {
            long count = 0;
            do
            {
                probe?.Look();
                if (sync)
                {
#pragma warning disable CA1849 // The row measures the synchronous Send().
                    session.Send(payload, encrypt: false);
#pragma warning restore CA1849
                }
                else
                {
                    await session.SendAsync(payload, encrypt: false).ConfigureAwait(false);
                }
                count++;
            }
            while (Stopwatch.GetTimestamp() < end);

            _ = Interlocked.Add(ref total, count);
        }

        Task[] workers = new Task[senders];
        for (int i = 0; i < senders; i++)
        {
            workers[i] = Task.Run(WorkAsync);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);

        using (Control last = new())
        {
            last.Initialize(Nalix.Abstractions.Networking.Protocols.ControlType.PING);
            using Control done = await session.RequestAsync<Control>(last, RequestOptions.Default.WithTimeout(30_000)).ConfigureAwait(false);
        }

        return (total, Stopwatch.GetElapsedTime(started).TotalSeconds, GC.GetTotalAllocatedBytes(precise: true) - allocated);
    }

    /// <summary>A session that only receives: one request releases a flood of frames that nothing asked for.</summary>
    internal static async Task ReceiveAsync()
    {
        using Server server = Server.Start();

        foreach (bool subscribed in new[] { false, true })
        {
            using TcpSession session = await server.ConnectAsync().ConfigureAwait(false);
            long received = 0;
            if (subscribed)
            {
                session.OnMessageReceived += (_, _) => received++;
            }

            using Control go = new();
            RequestOptions options = RequestOptions.Default.WithTimeout(60_000);
            double seconds = 0;
            long bytes = 0;
            const int Rounds = 5;

            for (int round = -2; round < Rounds; round++)
            {
                go.Initialize(LoopbackServer.FloodType);
                Nalix.Abstractions.Primitives.PacketHeader header = go.Header;
                header.SequenceId = LoopbackServer.FloodSequence;
                go.Header = header;

                long allocated = GC.GetTotalAllocatedBytes(precise: true);
                long started = Stopwatch.GetTimestamp();

                // A predicate, so the sequence id set here is left alone and the echo behind the flood ends the round.
                using Control done = await session.RequestAsync<Control>(go, options, static _ => true).ConfigureAwait(false);

                if (round >= 0)
                {
                    seconds += Stopwatch.GetElapsedTime(started).TotalSeconds;
                    bytes += GC.GetTotalAllocatedBytes(precise: true) - allocated;
                }
            }

            if (subscribed && received == 0)
            {
                throw new InvalidOperationException("Nothing was received.");
            }

            double frames = (double)Rounds * LoopbackServer.FloodFrames;
            Measure.Print(string.Create(CultureInfo.InvariantCulture, $"receive subscriber={subscribed}"), 1, seconds * 1e9 / frames, bytes / frames);
        }
    }

    private static async Task<(long Count, double Seconds, long Bytes)> RunAsync(TcpSession session, int inFlight, bool tryRequest, int milliseconds, Probe? probe)
    {
        RequestOptions options = RequestOptions.Default.WithTimeout(30_000);
        long total = 0;
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long started = Stopwatch.GetTimestamp();
        long end = started + (Stopwatch.Frequency * milliseconds / 1000);

        async Task WorkAsync()
        {
            using Control request = new();
            request.Initialize(Nalix.Abstractions.Networking.Protocols.ControlType.PING);
            long count = 0;
            do
            {
                probe?.Look();
                using Control reply = tryRequest
                    ? (await session.TryRequestAsync<Control>(request, options).ConfigureAwait(false)).Value!
                    : await session.RequestAsync<Control>(request, options).ConfigureAwait(false);
                count++;
            }
            while (Stopwatch.GetTimestamp() < end);

            _ = Interlocked.Add(ref total, count);
        }

        Task[] workers = new Task[inFlight];
        for (int i = 0; i < inFlight; i++)
        {
            workers[i] = Task.Run(WorkAsync);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return (total, Stopwatch.GetElapsedTime(started).TotalSeconds, GC.GetTotalAllocatedBytes(precise: true) - allocated);
    }

    private sealed class Probe(SemaphoreSlim sendLock)
    {
        private long _held;

        internal long Held => Interlocked.Read(ref _held);

        internal void Look()
        {
            if (sendLock.CurrentCount == 0)
            {
                _ = Interlocked.Increment(ref _held);
            }
        }
    }

    private sealed class Server(Process process, ushort port) : IDisposable
    {
        internal static Server Start()
        {
            ProcessStartInfo start = new(System.Environment.ProcessPath!, [typeof(Server).Assembly.Location, "server"])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            Process process = Process.Start(start)!;
            ushort port = ushort.Parse(process.StandardOutput.ReadLine()!, CultureInfo.InvariantCulture);
            return new Server(process, port);
        }

        internal async Task<TcpSession> ConnectAsync()
        {
            TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port });
            await session.ConnectAsync().ConfigureAwait(false);
            return session;
        }

        public void Dispose()
        {
            process.StandardInput.Close();
            process.WaitForExit();
            process.Dispose();
        }
    }
}
