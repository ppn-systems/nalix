// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Benchmarks.Shared;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Protocols;

namespace Nalix.Runtime.Benchmarks.Hosting;

/// <summary>
/// A received frame handed to <see cref="DefaultFrameProcessor"/>, run inline. Every thread drives its own
/// connection. The time is per frame of one thread.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
public class DefaultFrameProcessorBenchmarks
{
    private const int FramesPerThread = 100_000;

    private readonly List<IDisposable> _owned = [];
    private Connection[] _connections = [];
    private byte[] _frame = [];
    private InlineProtocol _protocol = null!;
    private WorkerThreads _workers = null!;

    public static IEnumerable<int> ThreadCounts => WorkerThreads.Counts;

    [ParamsSource(nameof(ThreadCounts))]
    public int Threads { get; set; }

    [Params(false, true)]
    public bool Encrypted { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        HostingPools.Configure();
        _protocol = new InlineProtocol();

        byte[] secret = new byte[Bytes32.Size];
        secret.AsSpan().Fill(0x7A);

        // Header without flags, then payload.
        _frame = new byte[32];
        if (this.Encrypted)
        {
            using BufferLease plain = BufferLease.CopyFrom(_frame);
            using IBufferLease sealedFrame = FrameCipher.EncryptFrame(plain.AsRef(), secret, seq: 1u, CipherSuiteType.Chacha20Poly1305);
            _frame = sealedFrame.Span.ToArray();
        }

        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(this.Threads);
        _owned.Add(listener);

        _connections = new Connection[this.Threads];
        for (int i = 0; i < this.Threads; i++)
        {
            Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(listener.LocalEndPoint!);
            Connection connection = new(listener.Accept(), _protocol)
            {
                Secret = new Bytes32(secret),
                Algorithm = CipherSuiteType.Chacha20Poly1305,
            };
            connection.AttachProtocol(_protocol);
            _connections[i] = connection;
            _owned.Add(connection);
            _owned.Add(client);
        }

        _workers = new WorkerThreads(this.Threads, this.Drive);
        this.ProcessFrame();

        if (_protocol.Messages == 0 || _connections[0].ErrorCount != 0)
        {
            throw new InvalidOperationException("The frame did not reach the protocol.");
        }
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

    [Benchmark(OperationsPerInvoke = FramesPerThread)]
    public void ProcessFrame() => _workers.Run();

    private void Drive(int index)
    {
        Connection connection = _connections[index];
        ISequenceCounter sequence = ((IConnection)connection).Transport.ReceiveSequence;
        for (int i = 0; i < FramesPerThread; i++)
        {
            // The same encrypted frame again would be refused as a replay.
            sequence.Reset();
            _ = connection.OnFrameReceived(BufferLease.CopyFrom(_frame));
        }
    }

    private sealed class InlineProtocol : Protocol, IFrameProcessor, IOpCodeExtractor
    {
        private readonly DefaultFrameProcessor _processor;

        public long Messages;

        public InlineProtocol()
        {
            _processor = new DefaultFrameProcessor(NullLogger.Instance, this);
            this.KeepConnectionOpen = true;
        }

        public override IFrameProcessor FrameProcessor => this;

        public override IOpCodeExtractor OpCodeExtractor => this;

        public bool SupportsInlineProcessing => true;

        public ushort Extract(ReadOnlySpan<byte> payload) => 0;

        public void ProcessFrame(object? sender, IConnectionEventArgs args) => _processor.ProcessFrame(sender, args);

        public override void ProcessMessage(object? sender, IConnectionEventArgs args)
        {
            // Read once by the setup; not counted afterwards, so that the threads share nothing here.
            if (Messages == 0)
            {
                Messages = 1;
            }
        }
    }
}
