// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Benchmarks.Shared.Payloads;
using Nalix.Environment.Memory;
using Nalix.Runtime.Internal.Pipelines;

namespace Nalix.Runtime.Benchmarks.Packets;

/// <summary>
/// Cost of turning a packet into a pooled lease, as the send path does. Time is per packet and per thread;
/// the allocation figure is for one packet on each thread.
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class PacketPipelineBenchmarks
{
    private const int Operations = 4096;

    private WorkerThreads _workers = null!;

    [ParamsAllValues]
    public PacketShape Shape { get; set; }

    [Params(1, 4)]
    public int Threads { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        Action[] bodies = new Action[this.Threads];
        for (int i = 0; i < bodies.Length; i++)
        {
            bodies[i] = this.CreateBody();
        }

        _workers = new WorkerThreads(this.Threads, index => bodies[index]());
    }

    [GlobalCleanup]
    public void Cleanup() => _workers.Dispose();

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Serialize() => _workers.Run();

    /// <summary>The loop of one thread, with its own packet.</summary>
    private Action CreateBody()
    {
        IPacket packet = PacketShapes.Create(this.Shape);
        return () =>
        {
            for (int i = 0; i < Operations; i++)
            {
                BufferLease lease = PacketPipeline.Serialize(packet);
                lease.Dispose();
            }
        };
    }
}
