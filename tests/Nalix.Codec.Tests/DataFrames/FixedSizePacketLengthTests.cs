// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class FixedSizePacketLengthTests
{
    [Fact]
    public void Length_WhenFixedSizePacketContainsUnmanagedTuples_MatchesSerializedByteCount()
    {
        TupleFixedPacket packet = new()
        {
            Code = 1,
            Pair = (2, 3),
            Padded = ((byte)4, 5L),
            Holder = new TupleHolder { Tag = 6, Pair = (7, 8) }
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);
        Assert.Equal(TupleFixedPacket.Size, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);

        TupleFixedPacket result = TupleFixedPacket.Deserialize(buffer);
        Assert.NotNull(result);
        Assert.Equal(packet.Code, result.Code);
        Assert.Equal(packet.Pair, result.Pair);
        Assert.Equal(packet.Padded, result.Padded);
        Assert.Equal(packet.Holder, result.Holder);
    }

    public struct TupleHolder
    {
        public byte Tag;
        public (int, int) Pair;
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class TupleFixedPacket : PacketBase<TupleFixedPacket>, IFixedSizeSerializable, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public int Code { get; set; }
        [SerializeOrder(1)]
        public (int, int) Pair { get; set; }
        [SerializeOrder(2)]
        public (byte, long) Padded { get; set; }
        [SerializeOrder(3)]
        public TupleHolder Holder { get; set; }
    }
}
