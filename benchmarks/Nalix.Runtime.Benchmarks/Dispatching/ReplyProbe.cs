// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Codec.ProtocolFrames;
using Nalix.Network.Connections;
using Nalix.Runtime.Dispatching;

namespace Nalix.Runtime.Benchmarks.Dispatching;

/// <summary>
/// A whole reply, run with <c>--reply</c>: <c>ReplyAsync</c> of a small packet over a real TCP connection whose peer
/// reads everything, on 1 and 4 threads with a connection each, without and with encryption. Each row is the median
/// of 9 samples.
/// </summary>
internal static class ReplyProbe
{
    private const int Samples = 9;
    private const int Operations = 100_000;

    public static void Run()
    {
#pragma warning disable CA2000 // The pool manager lives as long as the process.
        Nalix.Framework.Memory.Objects.ObjectPoolManager.Configure(new Nalix.Framework.Memory.Objects.ObjectPoolManager());
#pragma warning restore CA2000
        foreach (bool encrypted in new[] { false, true })
        {
            Measure(threads: 1, encrypted);
            Measure(threads: 4, encrypted);
        }
    }

    private static void Measure(int threads, bool encrypted)
    {
        Sender[] senders = new Sender[threads];
        for (int i = 0; i < threads; i++)
        {
            senders[i] = new Sender(encrypted);
        }

        using WorkerThreads workers = new(threads, index => senders[index].Send(Operations));
        for (int i = 0; i < 3; i++)
        {
            workers.Run();
        }

        double[] times = new double[Samples];
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            workers.Run();
            times[i] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / Operations;
        }

        double perReply = (GC.GetTotalAllocatedBytes(precise: true) - bytes) / ((double)Samples * Operations * threads);
        Array.Sort(times);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"ROW|(c) reply, {(encrypted ? "encrypted" : "plain")}, {threads} thread(s)|{times[Samples / 2]:F1}|{perReply:F1}"));

        foreach (Sender sender in senders)
        {
            sender.Dispose();
        }
    }

    private sealed class Sender : IDisposable
    {
        private readonly Socket _client;
        private readonly Connection _connection;
#pragma warning disable CA2213 // Packet and context live until the probe process ends.
        private readonly Control _reply = new();
        private readonly PacketContext<Control> _context = new();
#pragma warning restore CA2213

        public Sender(bool encrypted)
        {
            using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            _client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _client.Connect(listener.LocalEndPoint!);
            _connection = new Connection(listener.Accept(), new NoOpCode());
            if (encrypted)
            {
                _connection.Secret = new Bytes32(Enumerable.Range(1, Bytes32.Size).Select(i => (byte)i).ToArray());
            }

            PacketMetadata metadata = new(
                new PacketOpcodeAttribute(1), timeout: null, permission: null,
                encrypted ? new PacketEncryptionAttribute(true) : null, rateLimit: null);
#pragma warning disable CA2000 // The sender owns the packet for the run.
            _context.Initialize(new Control(), _connection, metadata, encryptedOnWire: encrypted, ownsPacket: false);
#pragma warning restore CA2000

            Thread reader = new(this.ReadAll) { IsBackground = true };
            reader.Start();
        }

        public void Send(int count)
        {
            for (int i = 0; i < count; i++)
            {
                ValueTask reply = _context.Sender.ReplyAsync(_reply);
                if (reply.IsCompletedSuccessfully)
                {
                    reply.GetAwaiter().GetResult();
                }
                else
                {
                    reply.AsTask().GetAwaiter().GetResult();
                }
            }
        }

        public void Dispose()
        {
            _connection.Dispose();
            _client.Dispose();
        }

        private void ReadAll()
        {
            byte[] buffer = new byte[64 * 1024];
            try
            {
                while (_client.Receive(buffer) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private sealed class NoOpCode : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
