// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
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
/// A connection that opens, receives one frame, is closed by its peer and is disposed, run with
/// <c>--receive-lifecycle [threads]</c>. With <c>--receive-lifecycle [threads] dispose</c> the server disposes the
/// connection while its receive is pending instead, and every batch is printed, because a cost that grows with the
/// number of connections does not show in a median. The sockets are connected before the clock starts. Time and bytes
/// are per connection, the bytes counted over all threads, and both include the end of the receive loop.
/// </summary>
internal static class ReceiveLifecycleProbe
{
    private const int PerBatch = 2_000;
    private const int Warmups = 4;
    private const int Batches = 9;
    private const int DisposeBatches = 16;

    public static void Run(int threads, bool dispose)
    {
        HostingPools.Configure();
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(PerBatch);

        byte[] frame = new byte[sizeof(ushort) + 32];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        FrameCounter counter = new();

        List<double> nanoseconds = [];
        List<double> bytes = [];
        (Socket Client, Socket Server)[] pairs = new (Socket, Socket)[PerBatch];
        using WorkerThreads workers = new(threads, index => Churn(index));

        for (int batch = 0; batch < (dispose ? DisposeBatches : Warmups + Batches); batch++)
        {
            for (int i = 0; i < PerBatch; i++)
            {
                Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                client.Connect(listener.LocalEndPoint!);
                if (!dispose)
                {
                    _ = client.Send(frame);
                }

                pairs[i] = (client, listener.Accept());
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long started = Stopwatch.GetTimestamp();
            workers.Run();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;

            if (dispose)
            {
                Console.WriteLine($"ReceiveLifecycle dispose threads={threads} batch={batch + 1} " +
                    $"ns/connection={elapsed.TotalNanoseconds / PerBatch:F0} B/connection={(double)allocated / PerBatch:F0}");
            }
            else if (batch >= Warmups)
            {
                nanoseconds.Add(elapsed.TotalNanoseconds / PerBatch);
                bytes.Add((double)allocated / PerBatch);
            }

            foreach ((Socket client, _) in pairs)
            {
                client.Dispose();
            }
        }

        if (dispose)
        {
            return;
        }

        nanoseconds.Sort();
        bytes.Sort();
        Console.WriteLine($"ReceiveLifecycle threads={threads} ns/connection={nanoseconds[Batches / 2]:F0} B/connection={bytes[Batches / 2]:F0}");

        void Churn(int worker)
        {
            for (int i = worker; i < PerBatch; i += threads)
            {
                using Connection connection = new(pairs[i].Server, counter);
                connection.MessageProcessing += counter.ProcessFrame;
                IConnection.ISocketTransport transport = connection;

                // In the dispose mode there is nothing to read, so this returns with the receive posted.
                ((IConnection)connection).Transport.BeginReceive();
                Task loop = transport.ReceiveLoopTask!;

                if (dispose)
                {
                    connection.Dispose();
                    loop.GetAwaiter().GetResult();
                    continue;
                }

                SpinWait wait = new();
                while (!counter.Received(connection))
                {
                    wait.SpinOnce();
                }

                // The peer ends its side first, so no receive is pending when the connection is disposed.
                pairs[i].Client.Shutdown(SocketShutdown.Send);
                loop.GetAwaiter().GetResult();
                connection.Dispose();
            }
        }
    }

    /// <summary>Marks a connection whose frame has arrived, without a lookup or an allocation of its own.</summary>
    private sealed class FrameCounter : IFrameProcessor, IOpCodeExtractor
    {
        public bool SupportsInlineProcessing => true;

        public ushort Extract(ReadOnlySpan<byte> payload) => 0;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
            => ((Connection)args.Connection).IdleTimeoutMs = -1;

        public bool Received(Connection connection) => connection.IdleTimeoutMs == -1;
    }
}
