// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketSizeShapeTests
{
    public enum Color : short
    {
        Red = 1,
        Blue = 2
    }

    public struct Raw
    {
        public long Tag;
        public long Value;
    }

    [GenerateFormatter]
    public struct Named
    {
        [SerializeOrder(0)] public int Id { get; set; }
        [SerializeOrder(1)] public string? Name { get; set; }
    }

    [GenerateFormatter]
    public sealed class Node
    {
        public static Node Create() => new();

        [SerializeOrder(0)] public string? Text { get; set; }
        [SerializeOrder(1)] public List<string>? Tags { get; set; }
    }

    [GenerateFormatter]
    public sealed class Tree
    {
        public static Tree Create() => new();

        [SerializeOrder(0)] public string Name { get; set; } = string.Empty;
        [SerializeOrder(1)] public List<Tree> Children { get; set; } = [];
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class ScalarPacket : PacketBase<ScalarPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7101;

        [SerializeOrder(0)] public int Number { get; set; }
        [SerializeOrder(1)] public Color Color { get; set; }
        [SerializeOrder(2)] public string? Text { get; set; }
        [SerializeOrder(3)] public int? MaybeNumber { get; set; }
        [SerializeOrder(4)] public Named? MaybeNamed { get; set; }
        [SerializeOrder(5)] public Raw Raw { get; set; }
        [SerializeOrder(6)] public (int, int) Pair { get; set; }
        [SerializeOrder(7)] public (string?, Color) Labelled { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class LeasePacket : PacketBase<LeasePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7102;

        [SerializeOrder(0)] public BufferLease? Payload { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class ArrayPacket : PacketBase<ArrayPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7103;

        [SerializeOrder(0)] public string[]? Strings { get; set; }
        [SerializeOrder(1)] public int[]? Numbers { get; set; }
        [SerializeOrder(2)] public int?[]? MaybeNumbers { get; set; }
        [SerializeOrder(3)] public Named?[]? MaybeNamed { get; set; }
        [SerializeOrder(4)] public Node[]? Nodes { get; set; }
        [SerializeOrder(5)] public Named[]? Named { get; set; }
        [SerializeOrder(6)] public string[][]? Jagged { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class SequencePacket : PacketBase<SequencePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7104;

        [SerializeOrder(0)] public List<int>? Numbers { get; set; }
        [SerializeOrder(1)] public List<string>? Strings { get; set; }
        [SerializeOrder(2)] public List<int?>? MaybeNumbers { get; set; }
        [SerializeOrder(3)] public List<Node>? Nodes { get; set; }
        [SerializeOrder(4)] public List<List<string>>? Nested { get; set; }
        [SerializeOrder(5)] public HashSet<string>? Set { get; set; }
        [SerializeOrder(6)] public Queue<string>? Queue { get; set; }
        [SerializeOrder(7)] public Stack<string>? Stack { get; set; }
        [SerializeOrder(8)] public IReadOnlyList<string>? ReadOnly { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class ImmutablePacket : PacketBase<ImmutablePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7105;

        [SerializeOrder(0)] public ImmutableArray<int> Numbers { get; set; }
        [SerializeOrder(1)] public ImmutableArray<string> Strings { get; set; }
        [SerializeOrder(2)] public ImmutableArray<int?> MaybeNumbers { get; set; }
        [SerializeOrder(3)] public ImmutableArray<Node> Nodes { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class DictionaryPacket : PacketBase<DictionaryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7106;

        [SerializeOrder(0)] public Dictionary<int, int>? Fixed { get; set; }
        [SerializeOrder(1)] public Dictionary<string, int>? ByName { get; set; }
        [SerializeOrder(2)] public Dictionary<int, string>? Names { get; set; }
        [SerializeOrder(3)] public Dictionary<string, List<string>>? Groups { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class MemoryPacket : PacketBase<MemoryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7107;

        [SerializeOrder(0)] public Memory<int> Numbers { get; set; }
        [SerializeOrder(1)] public ReadOnlyMemory<byte> Bytes { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class MemoryOfRawPacket : PacketBase<MemoryOfRawPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7108;

        [SerializeOrder(0)] public Memory<Raw> Items { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class NestingPacket : PacketBase<NestingPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7109;

        [SerializeOrder(0)] public ScalarPacket? Child { get; set; }
        [SerializeOrder(1)] public Node? Node { get; set; }
        [SerializeOrder(2)] public Named Named { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class PolymorphicPacket : PacketBase<PolymorphicPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7110;

        [SerializeOrder(0)] public IPacket? Child { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class TreePacket : PacketBase<TreePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7111;

        [SerializeOrder(0)] public Tree Root { get; set; } = new();
        [SerializeOrder(1)] public List<Tree>? Forest { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class TuplePacket : PacketBase<TuplePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7112;

        [SerializeOrder(0)] public List<(string?, int)>? Pairs { get; set; }
        [SerializeOrder(1)] public (int, string?)? Maybe { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class WideTuplePacket : PacketBase<WideTuplePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7113;

        [SerializeOrder(0)] public (int, int, int, int, int, string?) Wide { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class MemoryOfTuplePacket : PacketBase<MemoryOfTuplePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7114;

        [SerializeOrder(0)] public Memory<(int, byte)> Items { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class GridPacket : PacketBase<GridPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7115;

        [SerializeOrder(0)] public string[,]? Grid { get; set; }

        // The generated reset does not compile for a multidimensional array.
        public override void ResetForPool() => base.ResetForPool();
    }
}
