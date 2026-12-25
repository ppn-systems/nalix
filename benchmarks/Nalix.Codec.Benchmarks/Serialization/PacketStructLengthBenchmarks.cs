// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Benchmarks.Serialization;

/// <summary>A struct written as its memory image, without holes.</summary>
public struct BenchPoint
{
    /// <summary>First field.</summary>
    public long X;

    /// <summary>Second field.</summary>
    public long Y;
}

/// <summary>A packet with a struct member.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BenchStructPacket : PacketBase<BenchStructPacket>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => 7801;

    /// <summary>The struct.</summary>
    [SerializeOrder(0)] public BenchPoint Point { get; set; }
}

/// <summary>A packet with a list of structs that have a constant size.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BenchStructListPacket : PacketBase<BenchStructListPacket>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => 7802;

    /// <summary>The structs.</summary>
    [SerializeOrder(0)] public List<BenchPoint>? Points { get; set; }
}

/// <summary>A packet without any struct.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BenchPlainPacket : PacketBase<BenchPlainPacket>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => 7803;

    /// <summary>A number.</summary>
    [SerializeOrder(0)] public int Number { get; set; }

    /// <summary>A text.</summary>
    [SerializeOrder(1)] public string? Text { get; set; }
}

/// <summary>
/// Cost of <c>Length</c> for packets with and without structs. Time is per read and per thread.
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class PacketStructLengthBenchmarks
{
    private const int Operations = 65536;

    private WorkerThreads _workers = null!;
    private long _sink;

    /// <summary>Which packet is measured.</summary>
    [Params("Struct", "StructList", "Plain")]
    public string Shape { get; set; } = string.Empty;

    /// <summary>Number of threads, each with its own packet.</summary>
    [Params(1, 4)]
    public int Threads { get; set; }

    /// <summary>Creates the packets and the threads.</summary>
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

    /// <summary>Stops the threads.</summary>
    [GlobalCleanup]
    public void Cleanup() => _workers.Dispose();

    /// <summary>Reads <c>Length</c>.</summary>
    [Benchmark(OperationsPerInvoke = Operations)]
    public void Length() => _workers.Run();

    private Action CreateBody()
    {
        IPacket packet = this.Shape switch
        {
            "Struct" => new BenchStructPacket { Point = new BenchPoint { X = 1, Y = 2 } },
            "StructList" => new BenchStructListPacket { Points = [new BenchPoint { X = 1 }, new BenchPoint { Y = 2 }] },
            _ => new BenchPlainPacket { Number = 1, Text = "hello" }
        };

        return () =>
        {
            long total = 0;
            for (int i = 0; i < Operations; i++)
            {
                total += packet.Length;
            }

            _ = Interlocked.Add(ref _sink, total);
        };
    }
}
