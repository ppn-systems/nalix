// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Benchmarks.Shared;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Network.Connections;
using Nalix.Network.Protocols;

namespace Nalix.Network.Benchmarks.Transport;

/// <summary>
/// Small frames sent without a pause over loopback TCP to a protocol whose inline frame processor only counts them.
/// The time is per message of all connections together. A dropped frame fails the run.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
public class LoopbackReceiveBenchmarks
{
    private const int Messages = 2_000_000;
    private const int FramesPerSend = 500;
    private const int PayloadSize = 32;

    private readonly List<IDisposable> _owned = [];
    private readonly Dictionary<IConnection, Received> _received = [];
    private Connection[] _connections = [];
    private Received[] _counters = [];
    private Socket[] _clients = [];
    private byte[] _block = [];
    private WorkerThreads _senders = null!;
    private CountingProtocol _protocol = null!;

    [Params(1, 8, 32)]
    public int Connections { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        HostingPools.Configure();
        _protocol = new CountingProtocol(_received);

        const int FrameSize = sizeof(ushort) + PayloadSize;
        _block = new byte[FrameSize * FramesPerSend];
        for (int i = 0; i < FramesPerSend; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_block.AsSpan(i * FrameSize), FrameSize);
        }

        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(this.Connections);
        _owned.Add(listener);

        _connections = new Connection[this.Connections];
        _counters = new Received[this.Connections];
        _clients = new Socket[this.Connections];
        for (int i = 0; i < this.Connections; i++)
        {
            _clients[i] = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _clients[i].Connect(listener.LocalEndPoint!);
            _connections[i] = new Connection(listener.Accept(), _protocol);
            _connections[i].AttachProtocol(_protocol);
            _counters[i] = new Received();
            _received.Add(_connections[i], _counters[i]);
            _owned.Add(_connections[i]);
            _owned.Add(_clients[i]);
        }

        foreach (Connection connection in _connections)
        {
            ((IConnection)connection).Transport.BeginReceive();
        }

        _senders = new WorkerThreads(this.Connections, this.SendAll);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _senders.Dispose();
        for (int i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        _protocol.Dispose();
    }

    [Benchmark(OperationsPerInvoke = Messages)]
    public void Receive()
    {
        foreach (Received counter in _counters)
        {
            counter.Target += Messages / this.Connections;
        }

        _senders.Run();

        for (int i = 0; i < _counters.Length; i++)
        {
            if (!_counters[i].Done.WaitOne(TimeSpan.FromSeconds(30)) || _connections[i].PacketsDropped != 0)
            {
                throw new InvalidOperationException(
                    $"Frames lost: received={_counters[i].Count} expected={_counters[i].Target} dropped={_connections[i].PacketsDropped}");
            }
        }
    }

    private void SendAll(int index)
    {
        for (int sent = 0; sent < Messages / this.Connections; sent += FramesPerSend)
        {
            ReadOnlySpan<byte> rest = _block;
            while (!rest.IsEmpty)
            {
                rest = rest[_clients[index].Send(rest)..];
            }
        }
    }

    /// <summary>Written by one receive loop only.</summary>
    private sealed class Received
    {
        public long Count;
        public long Target;
        public readonly AutoResetEvent Done = new(false);
    }

    private sealed class CountingProtocol : Protocol, IFrameProcessor, IOpCodeExtractor
    {
        private readonly Dictionary<IConnection, Received> _received;

        public CountingProtocol(Dictionary<IConnection, Received> received)
        {
            _received = received;
            this.KeepConnectionOpen = true;
        }

        public override IFrameProcessor FrameProcessor => this;

        public override IOpCodeExtractor OpCodeExtractor => this;

        public bool SupportsInlineProcessing => true;

        public ushort Extract(ReadOnlySpan<byte> payload) => 0;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            Received received = _received[args.Connection];
            if (++received.Count == Volatile.Read(ref received.Target))
            {
                _ = received.Done.Set();
            }
        }

        public override void ProcessMessage(object? sender, IConnectionEventArgs args)
        {
        }
    }
}
