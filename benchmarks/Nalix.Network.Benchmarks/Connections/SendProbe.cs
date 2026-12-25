// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Network.Connections;

namespace Nalix.Network.Benchmarks.Connections;

/// <summary>
/// Synchronous 64-byte sends, each thread on a connection of its own whose peer drains it, run with
/// <c>--send [threads]</c>. Time is per send of all threads together, bytes per send are counted over all threads.
/// </summary>
internal static class SendProbe
{
    private const int PerThread = 200_000;
    private const int Warmups = 2;
    private const int Batches = 9;

    public static void Run(int threads)
    {
        HostingPools.Configure();
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(threads);

        byte[] payload = new byte[64];
        Connection[] connections = new Connection[threads];
        Socket[] clients = new Socket[threads];
        for (int i = 0; i < threads; i++)
        {
            Socket client = clients[i] = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(listener.LocalEndPoint!);
            connections[i] = new Connection(listener.Accept(), new Extractor());
            Thread drain = new(() => Drain(client)) { IsBackground = true };
            drain.Start();
        }

        List<double> nanoseconds = [];
        List<double> bytes = [];
        using WorkerThreads workers = new(threads, index =>
        {
            IConnection.ITransport transport = ((IConnection)connections[index]).Transport;
            for (int i = 0; i < PerThread; i++)
            {
                transport.Send(payload);
            }
        });

        for (int batch = 0; batch < Warmups + Batches; batch++)
        {
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long started = Stopwatch.GetTimestamp();
            workers.Run();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;

            if (batch >= Warmups)
            {
                nanoseconds.Add(elapsed.TotalNanoseconds / (PerThread * threads));
                bytes.Add((double)allocated / (PerThread * threads));
            }
        }

        nanoseconds.Sort();
        bytes.Sort();
        Console.WriteLine($"Send threads={threads} ns/send={nanoseconds[Batches / 2]:F1} B/send={bytes[Batches / 2]:F1}");
    }

    private static void Drain(Socket client)
    {
        byte[] buffer = new byte[64 * 1024];
        while (client.Receive(buffer) > 0)
        {
        }
    }

    private sealed class Extractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
