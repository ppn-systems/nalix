// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Benchmarks.Shared;
using Nalix.Environment.Memory;
using Nalix.Network.Connections;
using Nalix.Network.Protocols;

namespace Nalix.Network.Benchmarks.Connections;

/// <summary>
/// The per-message cost of the two connection paths a protocol counts on: a received message handed to an inline
/// frame processor, and the notification after a sent message with inline post-processing. Every thread drives its
/// own connection and all connections share one protocol. The time is per message of one thread.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
public class ProtocolCounterBenchmarks
{
    private const int MessagesPerThread = 100_000;

    private static readonly byte[] s_message = new byte[32];

    private readonly List<IDisposable> _owned = [];
    private Connection[] _connections = [];
    private Thread[] _workers = [];
    private Barrier? _start;
    private Barrier? _end;
    private BenchmarkProtocol _protocol = null!;
    private Action<Connection> _path = null!;
    private volatile bool _stopped;

    public static IEnumerable<int> ThreadCounts => [1, System.Environment.ProcessorCount];

    [ParamsSource(nameof(ThreadCounts))]
    public int Threads { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        try { Nalix.Framework.Memory.Objects.ObjectPoolManager.Configure(new Nalix.Framework.Memory.Objects.ObjectPoolManager()); }
        catch (InvalidOperationException) { }

        _protocol = new BenchmarkProtocol();

        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(this.Threads);
        _owned.Add(listener);

        _connections = new Connection[this.Threads];
        for (int i = 0; i < this.Threads; i++)
        {
            Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(listener.LocalEndPoint!);
            Connection connection = new(listener.Accept(), _protocol);

            connection.AttachProtocol(_protocol);
            connection.MessageProcessed += _protocol.PostProcessMessage;
            connection.MessageProcessing += _protocol.FrameProcessor.ProcessFrame;

            _connections[i] = connection;
            _owned.Add(connection);
            _owned.Add(client);
        }

        if (this.Threads == 1)
        {
            return;
        }

        // The benchmark thread only releases the workers and waits for them.
        _start = new Barrier(this.Threads + 1);
        _end = new Barrier(this.Threads + 1);
        _workers = new Thread[this.Threads];
        for (int i = 0; i < this.Threads; i++)
        {
            Connection connection = _connections[i];
            _workers[i] = new Thread(() => this.Work(connection)) { IsBackground = true };
            _workers[i].Start();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_workers.Length > 0)
        {
            _stopped = true;
            _ = _start!.SignalAndWait(Timeout.Infinite);
            foreach (Thread worker in _workers)
            {
                worker.Join();
            }

            _start.Dispose();
            _end!.Dispose();
        }

        for (int i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        _protocol.Dispose();
    }

    [Benchmark(OperationsPerInvoke = MessagesPerThread)]
    public void Receive() => this.Run(static connection => connection.OnFrameReceived(BufferLease.CopyFrom(s_message)));

    [Benchmark(OperationsPerInvoke = MessagesPerThread)]
    public void SendNotification() => this.Run(static connection => connection.OnFrameSent());

    private void Run(Action<Connection> path)
    {
        _path = path;
        if (this.Threads == 1)
        {
            Drive(path, _connections[0]);
            return;
        }

        _start!.SignalAndWait();
        _end!.SignalAndWait();
    }

    private void Work(Connection connection)
    {
        while (true)
        {
            _start!.SignalAndWait();
            if (_stopped)
            {
                return;
            }

            Drive(_path, connection);
            _end!.SignalAndWait();
        }
    }

    private static void Drive(Action<Connection> path, Connection connection)
    {
        for (int i = 0; i < MessagesPerThread; i++)
        {
            path(connection);
        }
    }

    /// <summary>Does nothing, on both paths inline.</summary>
    private sealed class BenchmarkProtocol : Protocol, IFrameProcessor, IOpCodeExtractor
    {
        public BenchmarkProtocol() => this.KeepConnectionOpen = true;

        public override IFrameProcessor FrameProcessor => this;

        public override IOpCodeExtractor OpCodeExtractor => this;

        public override bool SupportsInlinePostProcessing => true;

        public bool SupportsInlineProcessing => true;

        public ushort Extract(ReadOnlySpan<byte> payload) => 0;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
        }

        public override void ProcessMessage(object? sender, IConnectionEventArgs args)
        {
        }
    }
}
