// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketStructSizeTests
{
    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlinePrimitivesPacket : PacketBase<InlinePrimitivesPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7200;

        [SerializeOrder(0)] public Ints16 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineHolesPacket : PacketBase<InlineHolesPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7201;

        [SerializeOrder(0)] public Holes4 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineInStructPacket : PacketBase<InlineInStructPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7202;

        [SerializeOrder(0)] public InlineHolder Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineInFormatterPacket : PacketBase<InlineInFormatterPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7203;

        [SerializeOrder(0)] public FramedInline Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserGuidPacket : PacketBase<UserGuidPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7204;

        [SerializeOrder(0)] public Shadow.Guid Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserTimeSpanPacket : PacketBase<UserTimeSpanPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7205;

        [SerializeOrder(0)] public Shadow.TimeSpan Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserTimeOnlyPacket : PacketBase<UserTimeOnlyPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7206;

        [SerializeOrder(0)] public Shadow.TimeOnly Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserDateOnlyPacket : PacketBase<UserDateOnlyPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7207;

        [SerializeOrder(0)] public Shadow.DateOnly Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserDateTimeOffsetPacket : PacketBase<UserDateTimeOffsetPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7208;

        [SerializeOrder(0)] public Shadow.DateTimeOffset Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserBytes32Packet : PacketBase<UserBytes32Packet>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7209;

        [SerializeOrder(0)] public Shadow.Bytes32 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserBytes64Packet : PacketBase<UserBytes64Packet>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7210;

        [SerializeOrder(0)] public Shadow.Bytes64 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class NoHolesPacket : PacketBase<NoHolesPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7211;

        [SerializeOrder(0)] public Solid Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class WithHolesPacket : PacketBase<WithHolesPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7212;

        [SerializeOrder(0)] public Holed Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class PackOnePacket : PacketBase<PackOnePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7213;

        [SerializeOrder(0)] public Packed1 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class PackTwoPacket : PacketBase<PackTwoPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7214;

        [SerializeOrder(0)] public Packed2 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class PackFourPacket : PacketBase<PackFourPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7215;

        [SerializeOrder(0)] public Packed4 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class OverlapPacket : PacketBase<OverlapPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7216;

        [SerializeOrder(0)] public Overlapped Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class ExplicitSizePacket : PacketBase<ExplicitSizePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7217;

        [SerializeOrder(0)] public Sized9 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoLayoutPacket : PacketBase<AutoLayoutPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7218;

        [SerializeOrder(0)] public Auto Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfFieldPacket : PacketBase<HalfFieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7219;

        [SerializeOrder(0)] public WithHalf Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class Int128FieldPacket : PacketBase<Int128FieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7220;

        [SerializeOrder(0)] public WithInt128 Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class NintFieldPacket : PacketBase<NintFieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7221;

        [SerializeOrder(0)] public WithNint Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class TupleFieldPacket : PacketBase<TupleFieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7222;

        [SerializeOrder(0)] public WithTuple Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class DateTimeFieldPacket : PacketBase<DateTimeFieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7223;

        [SerializeOrder(0)] public WithDateTime Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class DateTimeOffsetFieldPacket : PacketBase<DateTimeOffsetFieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7224;

        [SerializeOrder(0)] public WithDateTimeOffset Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class OneTupleFieldPacket : PacketBase<OneTupleFieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7225;

        [SerializeOrder(0)] public WithOneTuple Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class SixTupleFieldPacket : PacketBase<SixTupleFieldPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7226;

        [SerializeOrder(0)] public WithSixTuple Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class SixNamedItemsPacket : PacketBase<SixNamedItemsPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7227;

        [SerializeOrder(0)] public (byte A, int B, byte C, long D, byte E, short F) Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class CapturedPacket : PacketBase<CapturedPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7228;

        [SerializeOrder(0)] public Captured Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class FormatterHolesPacket : PacketBase<FormatterHolesPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7229;

        [SerializeOrder(0)] public FramedHoles Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineNullablePacket : PacketBase<InlineNullablePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7230;

        [SerializeOrder(0)] public Quad? Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineNullableEmptyPacket : PacketBase<InlineNullableEmptyPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7231;

        [SerializeOrder(0)] public Quad? Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineArrayPacket : PacketBase<InlineArrayPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7232;

        [SerializeOrder(0)] public Quad[] Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineListPacket : PacketBase<InlineListPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7233;

        [SerializeOrder(0)] public List<Quad> Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineImmutablePacket : PacketBase<InlineImmutablePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7234;

        [SerializeOrder(0)] public ImmutableArray<Quad> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineMemoryPacket : PacketBase<InlineMemoryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7235;

        [SerializeOrder(0)] public Memory<Quad> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class InlineDictionaryPacket : PacketBase<InlineDictionaryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7236;

        [SerializeOrder(0)] public Dictionary<Quad, Quad> Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfNullablePacket : PacketBase<HalfNullablePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7237;

        [SerializeOrder(0)] public WithHalf? Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfNullableEmptyPacket : PacketBase<HalfNullableEmptyPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7238;

        [SerializeOrder(0)] public WithHalf? Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfArrayPacket : PacketBase<HalfArrayPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7239;

        [SerializeOrder(0)] public WithHalf[] Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfListPacket : PacketBase<HalfListPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7240;

        [SerializeOrder(0)] public List<WithHalf> Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfImmutablePacket : PacketBase<HalfImmutablePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7241;

        [SerializeOrder(0)] public ImmutableArray<WithHalf> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfMemoryPacket : PacketBase<HalfMemoryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7242;

        [SerializeOrder(0)] public Memory<WithHalf> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class HalfDictionaryPacket : PacketBase<HalfDictionaryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7243;

        [SerializeOrder(0)] public Dictionary<WithHalf, WithHalf> Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoNullablePacket : PacketBase<AutoNullablePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7244;

        [SerializeOrder(0)] public Auto? Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoNullableEmptyPacket : PacketBase<AutoNullableEmptyPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7245;

        [SerializeOrder(0)] public Auto? Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoArrayPacket : PacketBase<AutoArrayPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7246;

        [SerializeOrder(0)] public Auto[] Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoListPacket : PacketBase<AutoListPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7247;

        [SerializeOrder(0)] public List<Auto> Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoImmutablePacket : PacketBase<AutoImmutablePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7248;

        [SerializeOrder(0)] public ImmutableArray<Auto> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoMemoryPacket : PacketBase<AutoMemoryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7249;

        [SerializeOrder(0)] public Memory<Auto> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class AutoDictionaryPacket : PacketBase<AutoDictionaryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7250;

        [SerializeOrder(0)] public Dictionary<Auto, Auto> Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class MixedListPacket : PacketBase<MixedListPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7251;

        [SerializeOrder(0)] public List<FramedMixed> Value { get; set; } = default!;
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class FramedNothingPacket : PacketBase<FramedNothingPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7252;

        [SerializeOrder(0)] public FramedEmpty Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class MemoryFramedPacket : PacketBase<MemoryFramedPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7253;

        [SerializeOrder(0)] public Memory<FramedHoles> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class MemoryPairsPacket : PacketBase<MemoryPairsPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7254;

        [SerializeOrder(0)] public ReadOnlyMemory<(byte, long)> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class MemoryOffsetsPacket : PacketBase<MemoryOffsetsPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7255;

        [SerializeOrder(0)] public Memory<DateTimeOffset> Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class UserPacketHeaderPacket : PacketBase<UserPacketHeaderPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 7256;

        [SerializeOrder(0)] public Shadow.PacketHeader Value { get; set; }
    }

    // An inline array has no Equals or GetHashCode of its own: they throw.
}
