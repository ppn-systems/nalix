// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketBaseFormatterStructLengthTests
{
    [Fact]
    public void Length_WhenPacketContainsPaddedFormatterStruct_MatchesSerializedByteCount()
    {
        PaddedStructPacket packet = new()
        {
            Value = new PaddedStruct { Tag = 1, Number = long.MaxValue },
            Values = [new PaddedStruct { Tag = 2, Number = 3 }, new PaddedStruct { Tag = 4, Number = 5 }]
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);

        PaddedStructPacket result = PaddedStructPacket.Deserialize(buffer);
        Assert.NotNull(result);
        Assert.Equal(packet.Value, result.Value);
        Assert.Equal(packet.Values, result.Values);
    }

    [Fact]
    public void Deserialize_WhenFormatterStructHasIgnoredField_ReturnsTheSerializedValue()
    {
        IgnoredFieldStructPacket packet = new() { Value = new IgnoredFieldStruct { Kept = 7, Skipped = 9 } };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        IgnoredFieldStructPacket result = IgnoredFieldStructPacket.Deserialize(bytes);
        Assert.NotNull(result);
        Assert.Equal(7, result.Value.Kept);
        Assert.Equal(0, result.Value.Skipped);
    }

    [Fact]
    public void Length_WhenRawStructContainsFormatterStruct_UsesInMemoryLayout()
    {
        RawOuterPacket packet = new() { Value = new RawOuter { Inner = new PaddedStruct { Tag = 1, Number = 2 }, Trailer = 3 } };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        RawOuterPacket result = RawOuterPacket.Deserialize(bytes);
        Assert.NotNull(result);
        Assert.Equal(packet.Value, result.Value);
    }

    [GenerateFormatter]
    public partial struct PaddedStruct
    {
        public byte Tag { get; set; }
        public long Number { get; set; }
    }

    [GenerateFormatter]
    public partial struct IgnoredFieldStruct
    {
        public int Kept;

        [SerializeIgnore]
        public int Skipped;
    }

    // Written raw (no [GenerateFormatter]), so the nested formatter struct keeps its padded layout.
    public struct RawOuter
    {
        public PaddedStruct Inner;
        public byte Trailer;
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class PaddedStructPacket : PacketBase<PaddedStructPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public PaddedStruct Value { get; set; }
        [SerializeOrder(1)]
        public List<PaddedStruct> Values { get; set; } = [];
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class IgnoredFieldStructPacket : PacketBase<IgnoredFieldStructPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public IgnoredFieldStruct Value { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class RawOuterPacket : PacketBase<RawOuterPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public RawOuter Value { get; set; }
    }
}
