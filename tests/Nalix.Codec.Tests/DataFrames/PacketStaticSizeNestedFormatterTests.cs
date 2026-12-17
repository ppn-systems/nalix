// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.DataFrames;

/// <summary>
/// A nested <c>[GenerateFormatter]</c> class or struct has no length prefix, so it can take fewer than four bytes.
/// <see cref="PacketSchema{T}.StaticSize"/> must stay a lower bound, or Deserialize rejects a valid packet as too short.
/// </summary>
public sealed partial class PacketStaticSizeNestedFormatterTests
{
    [Fact]
    public void Deserialize_PacketWithOneByteNestedClass_ReturnsThePacket()
    {
        TinyFlagsPacket packet = new() { Name = string.Empty, Options = new TinyFlags { Value = 7 } };
        byte[] bytes = packet.Serialize();

        TinyFlagsPacket result = TinyFlagsPacket.Deserialize(bytes);

        Assert.True(PacketSchema<TinyFlagsPacket>.StaticSize <= bytes.Length);
        Assert.NotNull(result);
        Assert.Equal(string.Empty, result.Name);
        Assert.Equal(7, result.Options.Value);
    }

    [Fact]
    public void Deserialize_PacketWithNestedStructHoldingNullValue_ReturnsThePacket()
    {
        OptionalCountPacket packet = new() { Count = new OptionalCount { Value = null } };
        byte[] bytes = packet.Serialize();

        OptionalCountPacket result = OptionalCountPacket.Deserialize(bytes);

        Assert.True(PacketSchema<OptionalCountPacket>.StaticSize <= bytes.Length);
        Assert.NotNull(result);
        Assert.Null(result.Count.Value);
    }

    [GenerateFormatter]
    public sealed class TinyFlags
    {
        public static TinyFlags Create() => new();

        [SerializeOrder(0)]
        public byte Value { get; set; }
    }

    [GenerateFormatter]
    public partial struct OptionalCount
    {
        [SerializeOrder(0)]
        public int? Value { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class TinyFlagsPacket : PacketBase<TinyFlagsPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9996;

        [SerializeOrder(0)]
        public string Name { get; set; } = string.Empty;

        [SerializeOrder(1)]
        public TinyFlags Options { get; set; } = new();
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class OptionalCountPacket : PacketBase<OptionalCountPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9995;

        [SerializeOrder(0)]
        public OptionalCount Count { get; set; }
    }
}
