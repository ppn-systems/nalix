// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

// Linked into Nalix.Runtime.Benchmarks too, so both measure the same packets.

using System;
using System.Collections.Generic;
using System.Threading;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Benchmarks.Shapes;

/// <summary>The packets whose send cost is measured.</summary>
public enum PacketShape
{
    Fixed,
    ThreeStrings,
    LongString,
    StringArray,
    StringList,
    Dictionary,

    /// <summary>More chars than the 2048-byte writer of <c>Serialize()</c> has room for.</summary>
    HugeString,

    /// <summary>Fewer chars than that writer's room, but more UTF-8 bytes: the one case encoded twice.</summary>
    OverflowString
}

[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class FixedShapePacket : PacketBase<FixedShapePacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7A01;

    [SerializeOrder(0)] public int A { get; set; }
    [SerializeOrder(1)] public long B { get; set; }
    [SerializeOrder(2)] public Guid C { get; set; }
    [SerializeOrder(3)] public double D { get; set; }
}

[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ThreeStringShapePacket : PacketBase<ThreeStringShapePacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7A02;

    [SerializeOrder(0)] public string A { get; set; } = string.Empty;
    [SerializeOrder(1)] public string B { get; set; } = string.Empty;
    [SerializeOrder(2)] public string C { get; set; } = string.Empty;
}

[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class LongStringShapePacket : PacketBase<LongStringShapePacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7A03;

    [SerializeOrder(0)] public string Text { get; set; } = string.Empty;
}

[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class StringArrayShapePacket : PacketBase<StringArrayShapePacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7A04;

    [SerializeOrder(0)] public string[] Items { get; set; } = [];
}

[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class StringListShapePacket : PacketBase<StringListShapePacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7A05;

    [SerializeOrder(0)] public List<string> Items { get; set; } = [];
}

[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class DictionaryShapePacket : PacketBase<DictionaryShapePacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7A06;

    [SerializeOrder(0)] public Dictionary<string, int> Items { get; set; } = [];
}

/// <summary>Builds the packet of each shape.</summary>
public static class PacketShapes
{
    public static IPacket Create(PacketShape shape) => shape switch
    {
        PacketShape.Fixed => new FixedShapePacket { A = 1, B = 2, C = Guid.Empty, D = 3 },
        PacketShape.ThreeStrings => new ThreeStringShapePacket { A = Text(8), B = Text(16), C = Text(32) },
        PacketShape.LongString => new LongStringShapePacket { Text = Text(1024) },
        PacketShape.StringArray => new StringArrayShapePacket { Items = Items().ToArray() },
        PacketShape.StringList => new StringListShapePacket { Items = Items() },
        PacketShape.Dictionary => new DictionaryShapePacket { Items = Map() },
        PacketShape.HugeString => new LongStringShapePacket { Text = Text(4096) },
        PacketShape.OverflowString => new LongStringShapePacket { Text = new string('\u00e9', 1500) },
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    private static string Text(int length) => new('x', length);

    private static List<string> Items()
    {
        List<string> items = [];
        for (int i = 0; i < 8; i++)
        {
            items.Add(Text(16));
        }

        return items;
    }

    private static Dictionary<string, int> Map()
    {
        Dictionary<string, int> map = [];
        for (int i = 0; i < 8; i++)
        {
            map.Add("key-" + i, i);
        }

        return map;
    }
}

/// <summary>
/// Runs the same operation on persistent threads, so that one benchmark invocation is measured with one
/// and with several senders. Each thread gets its own state.
/// </summary>
public sealed class ShapeWorkers : IDisposable
{
    private readonly Action[] _bodies;
    private readonly Thread[] _threads;
    private readonly Barrier _start;
    private readonly Barrier _end;
    private volatile bool _stop;

    public ShapeWorkers(int threads, Func<Action> createBody)
    {
        _bodies = new Action[threads];
        for (int i = 0; i < threads; i++)
        {
            _bodies[i] = createBody();
        }

        _start = new Barrier(threads);
        _end = new Barrier(threads);
        _threads = new Thread[threads - 1];
        for (int i = 0; i < _threads.Length; i++)
        {
            Action body = _bodies[i + 1];
            _threads[i] = new Thread(() =>
            {
                while (true)
                {
                    _start.SignalAndWait();
                    if (_stop)
                    {
                        return;
                    }

                    body();
                    _end.SignalAndWait();
                }
            })
            { IsBackground = true };
            _threads[i].Start();
        }
    }

    public void Run()
    {
        _start.SignalAndWait();
        _bodies[0]();
        _end.SignalAndWait();
    }

    public void Dispose()
    {
        _stop = true;
        _start.SignalAndWait();
        foreach (Thread thread in _threads)
        {
            thread.Join();
        }

        _start.Dispose();
        _end.Dispose();
    }
}
