// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketTemporalValueTests
{
    public PacketTemporalValueTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public void RoundTrip_WhenTemporalFieldsAreAtTheirBounds_PreservesValues()
    {
        TemporalPacket packet = new()
        {
            At = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
            Day = DateOnly.MaxValue,
            Time = TimeOnly.MaxValue
        };

        TemporalPacket result = Assert.IsType<TemporalPacket>(PacketRegistry.Deserialize(packet.Serialize()));

        Assert.Equal(packet.At, result.At);
        Assert.Equal(DateTimeKind.Utc, result.At.Kind);
        Assert.Equal(packet.Day, result.Day);
        Assert.Equal(packet.Time, result.Time);
    }

    // Offsets are counted back from the end of the payload: At (8 bytes), Day (4), Time (8).
    [Theory]
    [InlineData(20, 8, 0x3FFF_FFFF_FFFF_FFFFUL)] // DateTime ticks past DateTime.MaxValue
    [InlineData(12, 4, 0xFFFF_FFFFUL)]           // DateOnly day number -1
    [InlineData(12, 4, 0x7FFF_FFFFUL)]           // DateOnly day number past DateOnly.MaxValue
    [InlineData(8, 8, ulong.MaxValue)]           // TimeOnly ticks past midnight
    public void TryDeserialize_WhenTemporalFieldIsOutOfRange_ReturnsFalse(int offsetFromEnd, int width, ulong raw)
    {
        TemporalPacket packet = new() { At = DateTime.UnixEpoch, Day = DateOnly.MinValue, Time = TimeOnly.MinValue };
        byte[] bytes = packet.Serialize();
        Span<byte> field = bytes.AsSpan(bytes.Length - offsetFromEnd, width);
        if (width == 8)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(field, raw);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(field, (uint)raw);
        }

        bool ok = PacketRegistry.TryDeserialize(bytes, out IPacket? result);

        Assert.False(ok);
        Assert.Null(result);
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class TemporalPacket : PacketBase<TemporalPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 0x7A9C;

        [SerializeOrder(0)]
        public DateTime At { get; set; }

        [SerializeOrder(1)]
        public DateOnly Day { get; set; }

        [SerializeOrder(2)]
        public TimeOnly Time { get; set; }
    }
}
