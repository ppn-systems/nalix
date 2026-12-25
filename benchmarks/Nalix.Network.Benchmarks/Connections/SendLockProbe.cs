// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Network.Connections;

namespace Nalix.Network.Benchmarks.Connections;

/// <summary>
/// The send lock of a TCP connection, run with <c>--send-lock</c>: taking it while it is free (1 and 4 threads, a
/// connection each), and 16 or 1,000 sends that wait for it and get it in turn. Each row is the median of 9 samples.
/// </summary>
internal static class SendLockProbe
{
    private const int Samples = 9;

    public static void Run()
    {
#pragma warning disable CA2000 // The pool manager lives as long as the process.
        Nalix.Framework.Memory.Objects.ObjectPoolManager.Configure(new Nalix.Framework.Memory.Objects.ObjectPoolManager());
#pragma warning restore CA2000
        using CancellationTokenSource source = new();
        foreach (CancellationToken token in (CancellationToken[])[CancellationToken.None, source.Token])
        {
            string kind = token.CanBeCanceled ? "cancelable token" : "None";
            Uncontended(threads: 1, _ => token, kind);
            Uncontended(threads: 4, _ => token, kind);
        }

        // Each dispatch worker has a token source of its own.
#pragma warning disable CA2000 // Disposed below, after the row.
        CancellationTokenSource[] sources = [new(), new(), new(), new()];
#pragma warning restore CA2000
        Uncontended(threads: 4, index => sources[index].Token, "cancelable token, a source per thread");
        Array.ForEach(sources, static s => s.Dispose());

        foreach (int waiters in (int[])[1, 2, 16, 1_000])
        {
            // A server sends from thread pool threads; a thread of its own shows what a state machine costs
            // when nothing hands it back to the thread that asks for the next one.
            Waiting(waiters, onThreadPool: true);
            Waiting(waiters, onThreadPool: false);
        }
    }

    private static void Uncontended(int threads, Func<int, CancellationToken> tokenOf, string kind)
    {
        const int Operations = 1_000_000;

        Pair[] pairs = new Pair[threads];
        for (int i = 0; i < threads; i++)
        {
            pairs[i] = new Pair();
        }

#pragma warning disable CA2012 // A free lock completes both calls at once; AsTask would allocate in the measured loop.
        using WorkerThreads workers = new(threads, index =>
        {
            IConnection.ITransport transport = pairs[index].Connection.Transport;
            CancellationToken token = tokenOf(index);
            for (int i = 0; i < Operations; i++)
            {
                IAsyncDisposable scope = transport.AcquireSendLockAsync(token).GetAwaiter().GetResult();
                scope.DisposeAsync().GetAwaiter().GetResult();
            }
        });
#pragma warning restore CA2012

        Report($"(a) acquire+release, {threads} thread(s), {kind}", Operations, Operations * threads, workers.Run);

        foreach (Pair pair in pairs)
        {
            pair.Dispose();
        }
    }

    private static void Waiting(int waiters, bool onThreadPool)
    {
        using Pair pair = new();
        IConnection.ITransport transport = pair.Connection.Transport;
        Task[] tasks = new Task[waiters];
        int rounds = Math.Max(100, 64_000 / waiters);

        async Task RoundsAsync()
        {
            for (int r = 0; r < rounds; r++)
            {
                IAsyncDisposable held = await transport.AcquireSendLockAsync(CancellationToken.None).ConfigureAwait(onThreadPool);
                for (int i = 0; i < tasks.Length; i++)
                {
                    tasks[i] = TakeAsync(transport);
                }

                await held.DisposeAsync().ConfigureAwait(onThreadPool);
                await Task.WhenAll(tasks).ConfigureAwait(onThreadPool);
            }
        }

        void Sample()
        {
            if (onThreadPool)
            {
                Task.Run(RoundsAsync).GetAwaiter().GetResult();
                return;
            }

#pragma warning disable CA2012 // The lock is free when it is taken, so both calls complete at once.
            for (int r = 0; r < rounds; r++)
            {
                IAsyncDisposable held = transport.AcquireSendLockAsync(CancellationToken.None).GetAwaiter().GetResult();
                for (int i = 0; i < tasks.Length; i++)
                {
                    tasks[i] = TakeAsync(transport);
                }

                held.DisposeAsync().GetAwaiter().GetResult();
                Task.WaitAll(tasks);
            }
#pragma warning restore CA2012
        }

        string driver = onThreadPool ? "thread pool" : "own thread";
        Report($"(b) {waiters} waiting sends, {driver}", waiters * rounds, waiters * rounds, Sample);
    }

    private static async Task TakeAsync(IConnection.ITransport transport)
    {
        IAsyncDisposable scope = await transport.AcquireSendLockAsync(CancellationToken.None).ConfigureAwait(false);
        await scope.DisposeAsync().ConfigureAwait(false);
    }

    /// <param name="name">The row.</param>
    /// <param name="timePerSample">Operations one thread does in one sample: the divisor of the time.</param>
    /// <param name="operationsPerSample">Operations of all threads in one sample: the divisor of the bytes.</param>
    /// <param name="sample">One sample.</param>
    private static void Report(string name, int timePerSample, int operationsPerSample, Action sample)
    {
        for (int i = 0; i < 3; i++)
        {
            sample();
        }

        double[] times = new double[Samples];
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            sample();
            times[i] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / timePerSample;
        }

        double perOperation = (GC.GetTotalAllocatedBytes(precise: true) - bytes) / ((double)Samples * operationsPerSample);
        Array.Sort(times);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"ROW|{name}|{times[Samples / 2]:F2}|{perOperation:F1}"));
    }

    private sealed class Pair : IDisposable
    {
        private readonly Socket _client;

        public Pair()
        {
            using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            _client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _client.Connect(listener.LocalEndPoint!);
            this.Connection = new Connection(listener.Accept(), new NoOpCode());
        }

        public Connection Connection { get; }

        public void Dispose()
        {
            this.Connection.Dispose();
            _client.Dispose();
        }
    }

    private sealed class NoOpCode : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
