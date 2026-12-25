// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Environment.Memory;
using Nalix.Network.Connections;

namespace Nalix.Network.Benchmarks.Connections;

/// <summary>
/// Sends, each thread on a connection of its own whose peer drains it, run with <c>--send [threads]</c>: the synchronous
/// 64-byte send, then the asynchronous sends (one frame, fragments, VarInt framing, a batch, and one whose write has to
/// wait for the peer). Time is per send of all threads together, bytes per send are counted over all threads.
/// </summary>
internal static class SendProbe
{
    private const int Warmups = 2;
    private const int Batches = 9;
    private const int FramesPerBatch = 16;

    public static void Run(int threads)
    {
        HostingPools.Configure();
        Shift();

        Measure("sync-64", threads, 200_000, 64, (transport, payload, count) =>
        {
            for (int i = 0; i < count; i++)
            {
                transport.Send(payload);
            }
        });
        Measure("async-64", threads, 200_000, 64, SendAsync);
        Measure("async-30000", threads, 40_000, 30_000, SendAsync);
        Measure("async-60000-fragmented", threads, 20_000, 60_000, SendAsync);
        Measure("async-varint-64", threads, 200_000, 64, SendAsync, TransportFraming.VarIntLengthPrefixed);
        Measure("async-batch-16x64", threads, 40_000, 64, SendBatches);
        Measure("async-wait-30000", threads, 2_000, 30_000, SendAsync, socketBuffer: 4096);
    }

    /// <summary>
    /// Compiles SEND_SHIFT unrelated methods first, so that code placement differs from one process to the next.
    /// </summary>
    private static void Shift()
    {
        int left = int.TryParse(System.Environment.GetEnvironmentVariable("SEND_SHIFT"), out int count) ? count : 0;
        foreach (Type type in typeof(object).Assembly.GetTypes())
        {
            foreach (System.Reflection.MethodInfo method in type.GetMethods(System.Reflection.BindingFlags.DeclaredOnly
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            {
                if (left <= 0)
                {
                    return;
                }

                if (!method.IsGenericMethodDefinition && !type.ContainsGenericParameters && method.GetMethodBody() is not null)
                {
                    System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    left--;
                }
            }
        }
    }

    private static void SendAsync(IConnection.ITransport transport, byte[] payload, int count) =>
        Loop(transport, payload, count).GetAwaiter().GetResult();

    private static async Task Loop(IConnection.ITransport transport, byte[] payload, int count)
    {
        for (int i = 0; i < count; i++)
        {
            await transport.SendAsync(payload).ConfigureAwait(false);
        }
    }

    private static void SendBatches(IConnection.ITransport transport, byte[] payload, int count) =>
        BatchLoop(transport, payload, count).GetAwaiter().GetResult();

    private static async Task BatchLoop(IConnection.ITransport transport, byte[] payload, int count)
    {
        IBufferLease[] frames = new IBufferLease[FramesPerBatch];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = BufferLease.CopyFrom(payload);
        }

        for (int i = 0; i < count; i++)
        {
            await transport.SendAsyncCore(frames).ConfigureAwait(false);
        }

        foreach (IBufferLease frame in frames)
        {
            frame.Dispose();
        }
    }

    private static void Measure(
        string row, int threads, int perThread, int payloadSize, Action<IConnection.ITransport, byte[], int> send,
        TransportFraming? framing = null, int socketBuffer = 0)
    {
        if (System.Environment.GetEnvironmentVariable("SEND_ROW") is { Length: > 0 } only && only != row)
        {
            return;
        }

        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(threads);

        byte[] payload = new byte[payloadSize];
        Connection[] connections = new Connection[threads];
        Socket[] clients = new Socket[threads];
        Thread[] drains = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            Socket client = clients[i] = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            if (socketBuffer > 0)
            {
                client.ReceiveBufferSize = socketBuffer;
            }

            client.Connect(listener.LocalEndPoint!);
            Socket server = listener.Accept();
            server.NoDelay = true;
            if (socketBuffer > 0)
            {
                server.SendBufferSize = socketBuffer;
            }

            connections[i] = new Connection(server, new Extractor());
            if (framing is { } mode)
            {
                ((IConnection)connections[i]).Transport.UseFraming(mode);
            }

            drains[i] = new Thread(() => Drain(client)) { IsBackground = true };
            drains[i].Start();
        }

        List<double> nanoseconds = [];
        List<double> bytes = [];
        using (WorkerThreads workers = new(threads, index => send(((IConnection)connections[index]).Transport, payload, perThread)))
        {
            for (int batch = 0; batch < Warmups + Batches; batch++)
            {
                long allocated = GC.GetTotalAllocatedBytes(precise: true);
                long started = Stopwatch.GetTimestamp();
                workers.Run();
                TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
                allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;

                if (batch >= Warmups)
                {
                    nanoseconds.Add(elapsed.TotalNanoseconds / (perThread * threads));
                    bytes.Add((double)allocated / (perThread * threads));
                }
            }
        }

        nanoseconds.Sort();
        bytes.Sort();
        Console.WriteLine($"Send row={row} threads={threads} ns/send={nanoseconds[Batches / 2]:F1} B/send={bytes[Batches / 2]:F1}");

        for (int i = 0; i < threads; i++)
        {
            connections[i].Dispose();
            drains[i].Join();
            clients[i].Dispose();
        }
    }

    private static void Drain(Socket client)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            while (client.Receive(buffer) > 0)
            {
            }
        }
        catch (SocketException)
        {
            // The connection was disposed with the row.
        }
    }

    private sealed class Extractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
