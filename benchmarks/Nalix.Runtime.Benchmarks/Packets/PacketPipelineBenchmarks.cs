// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using BenchmarkDotNet.Attributes;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Benchmarks.Shapes;
using Nalix.Environment.Memory;
using Nalix.Runtime.Internal.Pipelines;

namespace Nalix.Runtime.Benchmarks.Packets;

/// <summary>
/// Cost of turning a packet into a pooled lease, as the send path does. Time is per packet and per thread;
/// the allocation figure is for one packet on each thread.
/// </summary>
[MemoryDiagnoser]
public class PacketPipelineBenchmarks
{
    private const int Operations = 4096;

    private ShapeWorkers _workers = null!;

    [ParamsAllValues]
    public PacketShape Shape { get; set; }

    [Params(1, 4)]
    public int Threads { get; set; }

    [GlobalSetup]
    public void Setup() => _workers = new ShapeWorkers(this.Threads, () =>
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
    });

    [GlobalCleanup]
    public void Cleanup() => _workers.Dispose();

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Serialize() => _workers.Run();
}
