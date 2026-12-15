// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketBaseTupleItemLengthTests
{
    [Fact]
    public void Length_WhenCollectionsHoldPaddedUnmanagedTuples_MatchesSerializedByteCount()
    {
        TupleItemPacket packet = new()
        {
            List = [(1, true), (2, false)],
            Array = [(3, true)],
            Map = new Dictionary<int, (int, bool)> { [4] = (5, false) },
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[bytes.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(bytes.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Length_WhenTupleHoldsPaddedUnmanagedTuple_MatchesSerializedByteCount()
    {
        NestedTuplePacket packet = new() { Pair = ("abc", (6, true)) };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[bytes.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(bytes.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class TupleItemPacket : PacketBase<TupleItemPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;

        [SerializeOrder(0)]
        public List<(int, bool)>? List { get; set; }

        [SerializeOrder(1)]
        public (int, bool)[]? Array { get; set; }

        [SerializeOrder(2)]
        public Dictionary<int, (int, bool)>? Map { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class NestedTuplePacket : PacketBase<NestedTuplePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;

        public (string, (int, bool)) Pair { get; set; }
    }
}
