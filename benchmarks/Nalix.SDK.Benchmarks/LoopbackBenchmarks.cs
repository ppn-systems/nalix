// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Globalization;
using Nalix.Abstractions;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Benchmarks;

/// <summary>One real <see cref="TcpSession"/> over loopback. Time is wall time per request or per frame.</summary>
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
            _ = await RunAsync(session, inFlight, tryRequest, 500).ConfigureAwait(false);
            (long count, double seconds, long bytes) = await RunAsync(session, inFlight, tryRequest, MeasureMs).ConfigureAwait(false);
            Measure.Print(name, inFlight, seconds * 1e9 / count, (double)bytes / count);
        }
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
                go.Initialize(Nalix.Abstractions.Networking.Protocols.ControlType.PING);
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

    private static async Task<(long Count, double Seconds, long Bytes)> RunAsync(TcpSession session, int inFlight, bool tryRequest, int milliseconds)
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
