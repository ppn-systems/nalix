// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Benchmarks.Shared.Payloads;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Benchmarks.Serialization;

/// <summary>
/// Cost of sizing and serializing one packet. Time is per packet and per thread; the allocation figure is
/// for one packet on each thread.
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class PacketSizeBenchmarks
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
    public void SizeAndSerialize() => _workers.Run();

    /// <summary>The loop of one thread, with its own packet.</summary>
    private Action CreateBody()
    {
        IPacket packet = PacketShapes.Create(this.Shape);
        byte[] buffer = new byte[packet.Length];
        return () =>
        {
            for (int i = 0; i < Operations; i++)
            {
                if (packet.Length > buffer.Length)
                {
                    return;
                }

                _ = packet.Serialize(buffer);
            }
        };
    }
}

/// <summary>One read of <c>Length</c>: what a send that only needs it for a diagnostic message pays.</summary>
[MemoryDiagnoser]
public class PacketLengthBenchmarks
{
    private IPacket _packet = null!;

    [ParamsAllValues]
    public PacketShape Shape { get; set; }

    [GlobalSetup]
    public void Setup() => _packet = PacketShapes.Create(this.Shape);

    [Benchmark]
    public int Length() => _packet.Length;
}

/// <summary>
/// The paths compiled with <c>AggressiveOptimization</c>: serialization to a new array, the registry's
/// deserialization and the generated formatters it calls.
/// </summary>
[MemoryDiagnoser]
public class PacketReadBenchmarks
{
    private IPacket _packet = null!;
    private byte[] _bytes = null!;

    [Params(PacketShape.Fixed, PacketShape.ThreeStrings, PacketShape.LongString, PacketShape.StringList,
        PacketShape.HugeString, PacketShape.OverflowString)]
    public PacketShape Shape { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        PacketRegistry.Build();
        _packet = PacketShapes.Create(this.Shape);
        _bytes = _packet.Serialize();
    }

    [Benchmark]
    public byte[] SerializeToArray() => _packet.Serialize();

    [Benchmark]
    public bool TryDeserialize()
    {
        bool ok = PacketRegistry.TryDeserialize(_bytes, out IPacket? packet);
        (packet as System.IDisposable)?.Dispose();
        return ok;
    }
}
