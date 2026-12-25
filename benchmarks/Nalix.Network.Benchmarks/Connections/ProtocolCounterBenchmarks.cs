// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Benchmarks.Shared;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Environment.Memory;
using Nalix.Network.Connections;
using Nalix.Network.Protocols;

namespace Nalix.Network.Benchmarks.Connections;

/// <summary>
/// The per-message cost of the two connection paths a protocol counts on: a received message handed to an inline
/// frame processor, and the notification after a sent message with inline post-processing; and of the part both share,
/// renting and disposing the event arguments. Every thread drives its
/// own connection and all connections share one protocol. The time is per message of one thread.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
public class ProtocolCounterBenchmarks
{
    private const int MessagesPerThread = 100_000;

    private static readonly byte[] s_message = new byte[32];

    private readonly List<IDisposable> _owned = [];
    private Connection[] _connections = [];
    private WorkerThreads _workers = null!;
    private BenchmarkProtocol _protocol = null!;
    private Action<Connection> _path = null!;

    public static IEnumerable<int> ThreadCounts => WorkerThreads.Counts;

    [ParamsSource(nameof(ThreadCounts))]
    public int Threads { get; set; }

    /// <summary>Whether the lease and buffer pools are configured as Nalix.Hosting configures them.</summary>
    [Params(false, true)]
    public bool ServerPools { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        if (this.ServerPools)
        {
            HostingPools.Configure();
        }
        else
        {
            Nalix.Framework.Memory.Objects.ObjectPoolManager.Configure(new Nalix.Framework.Memory.Objects.ObjectPoolManager());
        }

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

            _connections[i] = connection;
            _owned.Add(connection);
            _owned.Add(client);
        }

        _workers = new WorkerThreads(this.Threads, this.Drive);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _workers.Dispose();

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

    [Benchmark(OperationsPerInvoke = MessagesPerThread)]
    public void RentAndDispose() => this.Run(static connection =>
    {
        ConnectionEventArgs args = connection.AcquireEventArgs();
        args.Initialize(connection);
        args.Dispose();
    });

    private void Run(Action<Connection> path)
    {
        _path = path;
        _workers.Run();
    }

    private void Drive(int index)
    {
        Action<Connection> path = _path;
        Connection connection = _connections[index];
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
