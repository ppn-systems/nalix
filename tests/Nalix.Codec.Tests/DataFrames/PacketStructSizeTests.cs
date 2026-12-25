// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Codec.Serialization;
using Nalix.Codec.Serialization.Formatters.Primitives;

namespace Nalix.Codec.Tests.DataFrames;

/// <summary>
/// The size of a packet against the bytes it writes, for every shape of struct a member can be.
/// </summary>
public sealed partial class PacketStructSizeTests
{
    static PacketStructSizeTests()
    {
        FormatterProvider.RegisterAllFormatters<Quad>();
        FormatterProvider.RegisterAllFormatters<WithHalf>();
        FormatterProvider.RegisterAllFormatters<Auto>();
        FormatterProvider.RegisterDictionary<Quad, Quad>();
        FormatterProvider.RegisterDictionary<WithHalf, WithHalf>();
        FormatterProvider.RegisterDictionary<Auto, Auto>();

        // Only the Memory formatter: the generated formatter of the struct has to stay.
        FormatterProvider.Register(new MemoryFormatter<FramedHoles>());
        FormatterProvider.Register(new ReadOnlyMemoryFormatter<(byte, long)>());
    }

    private static readonly Dictionary<string, IRow> s_rows = new()
    {
        ["inline-array-of-primitives"] = Row<InlinePrimitivesPacket>.Of(
            static () => new() { Value = Sequence<Ints16, int>(1, 2, 3) },
            static p => p.Value),
        ["inline-array-of-structs-with-holes"] = Row<InlineHolesPacket>.Of(
            static () => new() { Value = Pair<Holes4, Holed>(Holes(1), Holes(2)) },
            static p => p.Value),
        ["inline-array-inside-struct"] = Row<InlineInStructPacket>.Of(
            static () => new() { Value = new() { Tag = 9, Data = Sequence<Ints16, int>(4, 5) } },
            static p => p.Value),
        ["inline-array-inside-formatter-struct"] = Row<InlineInFormatterPacket>.Of(
            static () => new() { Value = new() { Tag = 9, Data = Sequence<Ints16, int>(4, 5) } },
            static p => p.Value),
        ["user-struct-named-guid"] = Row<UserGuidPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2, C = 3 } },
            static p => p.Value),
        ["user-struct-named-timespan"] = Row<UserTimeSpanPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2 } },
            static p => p.Value),
        ["user-struct-named-timeonly"] = Row<UserTimeOnlyPacket>.Of(
            static () => new() { Value = new() { A = 1 } },
            static p => p.Value),
        ["user-struct-named-dateonly"] = Row<UserDateOnlyPacket>.Of(
            static () => new() { Value = new() { A = 1 } },
            static p => p.Value),
        ["user-struct-named-datetimeoffset"] = Row<UserDateTimeOffsetPacket>.Of(
            static () => new() { Value = new() { A = 1 } },
            static p => p.Value),
        ["user-struct-named-bytes32"] = Row<UserBytes32Packet>.Of(
            static () => new() { Value = new() { A = 1 } },
            static p => p.Value),
        ["user-struct-named-bytes64"] = Row<UserBytes64Packet>.Of(
            static () => new() { Value = new() { A = 1 } },
            static p => p.Value),
        ["struct-without-holes"] = Row<NoHolesPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2 } },
            static p => p.Value),
        ["struct-with-holes"] = Row<WithHolesPacket>.Of(
            static () => new() { Value = Holes(1) },
            static p => p.Value),
        ["struct-with-pack-1"] = Row<PackOnePacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2, C = 3 } },
            static p => p.Value),
        ["struct-with-pack-2"] = Row<PackTwoPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2, C = 3 } },
            static p => p.Value),
        ["struct-with-pack-4"] = Row<PackFourPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2, C = 3 } },
            static p => p.Value),
        ["struct-with-overlapping-fields"] = Row<OverlapPacket>.Of(
            static () => new() { Value = new() { Wide = 0x0102030405060708, Tail = 9 } },
            static p => p.Value),
        ["struct-with-explicit-size"] = Row<ExplicitSizePacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2 } },
            static p => p.Value),
        ["struct-with-automatic-layout"] = Row<AutoLayoutPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2, C = 3 } },
            static p => p.Value),
        ["struct-with-half-field"] = Row<HalfFieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = (Half)2.5, C = 3 } },
            static p => p.Value),
        ["struct-with-int128-field"] = Row<Int128FieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2 } },
            static p => p.Value),
        ["struct-with-nint-field"] = Row<NintFieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2 } },
            static p => p.Value),
        ["struct-with-tuple-field"] = Row<TupleFieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = (2, 3) } },
            static p => p.Value),
        ["struct-with-datetime-field"] = Row<DateTimeFieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = new DateTime(2026, 1, 2), C = 3 } },
            static p => p.Value),
        ["struct-with-datetimeoffset-field"] = Row<DateTimeOffsetFieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(7)), C = 3 } },
            static p => p.Value),
        ["struct-with-one-item-tuple-field"] = Row<OneTupleFieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = new ValueTuple<int>(2), C = 3 } },
            static p => p.Value),
        ["struct-with-six-item-tuple-field"] = Row<SixTupleFieldPacket>.Of(
            static () => new() { Value = new() { A = 1, B = (1, 2, 3, 4, 5, 6), C = 3 } },
            static p => p.Value),
        ["tuple-of-six-named-items"] = Row<SixNamedItemsPacket>.Of(
            static () => new() { Value = (1, 2, 3, 4, 5, 6) },
            static p => p.Value),
        ["struct-with-captured-constructor-parameters"] = Row<CapturedPacket>.Of(
            static () => new() { Value = new(1, 2) },
            static p => p.Value),
        ["formatter-struct-with-holes"] = Row<FormatterHolesPacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2 } },
            static p => p.Value),
        ["inline-array-nullable"] = Row<InlineNullablePacket>.Of(
            static () => new() { Value = Sequence<Quad, int>(1, 2) },
            static p => p.Value),
        ["inline-array-nullable-empty"] = Row<InlineNullableEmptyPacket>.Of(
            static () => new() { Value = null },
            static p => p.Value),
        ["inline-array-array"] = Row<InlineArrayPacket>.Of(
            static () => new() { Value = [Sequence<Quad, int>(1, 2), Sequence<Quad, int>(3, 4)] },
            static p => p.Value),
        ["inline-array-list"] = Row<InlineListPacket>.Of(
            static () => new() { Value = [Sequence<Quad, int>(1, 2), Sequence<Quad, int>(3, 4)] },
            static p => p.Value),
        ["inline-array-immutable-array"] = Row<InlineImmutablePacket>.Of(
            static () => new() { Value = [Sequence<Quad, int>(1, 2), Sequence<Quad, int>(3, 4)] },
            static p => p.Value),
        ["inline-array-memory"] = Row<InlineMemoryPacket>.Of(
            static () => new() { Value = new Quad[] { Sequence<Quad, int>(1, 2), Sequence<Quad, int>(3, 4) } },
            static p => p.Value.ToArray()),
        ["inline-array-dictionary"] = Row<InlineDictionaryPacket>.Of(
            static () => new() { Value = new() { [Sequence<Quad, int>(1, 2)] = Sequence<Quad, int>(3, 4), [Sequence<Quad, int>(3, 4)] = Sequence<Quad, int>(1, 2) } },
            static p => p.Value),
        ["half-struct-nullable"] = Row<HalfNullablePacket>.Of(
            static () => new() { Value = new() { A = 1, B = (Half)2.5, C = 3 } },
            static p => p.Value),
        ["half-struct-nullable-empty"] = Row<HalfNullableEmptyPacket>.Of(
            static () => new() { Value = null },
            static p => p.Value),
        ["half-struct-array"] = Row<HalfArrayPacket>.Of(
            static () => new() { Value = [new() { A = 1, B = (Half)2.5, C = 3 }, new() { A = 4, B = (Half)5.5, C = 6 }] },
            static p => p.Value),
        ["half-struct-list"] = Row<HalfListPacket>.Of(
            static () => new() { Value = [new() { A = 1, B = (Half)2.5, C = 3 }, new() { A = 4, B = (Half)5.5, C = 6 }] },
            static p => p.Value),
        ["half-struct-immutable-array"] = Row<HalfImmutablePacket>.Of(
            static () => new() { Value = [new() { A = 1, B = (Half)2.5, C = 3 }, new() { A = 4, B = (Half)5.5, C = 6 }] },
            static p => p.Value),
        ["half-struct-memory"] = Row<HalfMemoryPacket>.Of(
            static () => new() { Value = new WithHalf[] { new() { A = 1, B = (Half)2.5, C = 3 }, new() { A = 4, B = (Half)5.5, C = 6 } } },
            static p => p.Value.ToArray()),
        ["half-struct-dictionary"] = Row<HalfDictionaryPacket>.Of(
            static () => new() { Value = new() { [new() { A = 1, B = (Half)2.5, C = 3 }] = new() { A = 4, B = (Half)5.5, C = 6 }, [new() { A = 4, B = (Half)5.5, C = 6 }] = new() { A = 1, B = (Half)2.5, C = 3 } } },
            static p => p.Value),
        ["auto-struct-nullable"] = Row<AutoNullablePacket>.Of(
            static () => new() { Value = new() { A = 1, B = 2, C = 3 } },
            static p => p.Value),
        ["auto-struct-nullable-empty"] = Row<AutoNullableEmptyPacket>.Of(
            static () => new() { Value = null },
            static p => p.Value),
        ["auto-struct-array"] = Row<AutoArrayPacket>.Of(
            static () => new() { Value = [new() { A = 1, B = 2, C = 3 }, new() { A = 4, B = 5, C = 6 }] },
            static p => p.Value),
        ["auto-struct-list"] = Row<AutoListPacket>.Of(
            static () => new() { Value = [new() { A = 1, B = 2, C = 3 }, new() { A = 4, B = 5, C = 6 }] },
            static p => p.Value),
        ["auto-struct-immutable-array"] = Row<AutoImmutablePacket>.Of(
            static () => new() { Value = [new() { A = 1, B = 2, C = 3 }, new() { A = 4, B = 5, C = 6 }] },
            static p => p.Value),
        ["auto-struct-memory"] = Row<AutoMemoryPacket>.Of(
            static () => new() { Value = new Auto[] { new() { A = 1, B = 2, C = 3 }, new() { A = 4, B = 5, C = 6 } } },
            static p => p.Value.ToArray()),
        ["auto-struct-dictionary"] = Row<AutoDictionaryPacket>.Of(
            static () => new() { Value = new() { [new() { A = 1, B = 2, C = 3 }] = new() { A = 4, B = 5, C = 6 }, [new() { A = 4, B = 5, C = 6 }] = new() { A = 1, B = 2, C = 3 } } },
            static p => p.Value),
        ["list-of-formatter-struct-holding-raw-struct"] = Row<MixedListPacket>.Of(
            static () => new() { Value = [new() { Id = 1, Raw = Holes(1) }, new() { Id = 2, Raw = Holes(2) }] },
            static p => p.Value),
        ["formatter-struct-without-members"] = Row<FramedNothingPacket>.Of(
            static () => new() { Value = new() },
            static p => p.Value),
        ["memory-of-formatter-struct"] = Row<MemoryFramedPacket>.Of(
            static () => new() { Value = new FramedHoles[] { new() { A = 1, B = 2 }, new() { A = 3, B = 4 } } },
            static p => p.Value.ToArray()),
        ["memory-of-tuple"] = Row<MemoryPairsPacket>.Of(
            static () => new() { Value = new (byte, long)[] { (1, 2), (3, 4) } },
            static p => p.Value.ToArray()),
        ["memory-of-datetimeoffset"] = Row<MemoryOffsetsPacket>.Of(
            static () => new() { Value = new DateTimeOffset[] { new(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(7)), DateTimeOffset.UnixEpoch } },
            static p => p.Value.ToArray()),
        ["user-struct-named-packetheader"] = Row<UserPacketHeaderPacket>.Of(
            static () => new() { Value = new() { A = 1 } },
            static p => p.Value),
    };

    public static TheoryData<string> Rows() => [.. s_rows.Keys];

    [Theory]
    [MemberData(nameof(Rows))]
    public void Length_WithEveryStructShape_EqualsTheBytesWritten(string row) => s_rows[row].AssertLength();

    [Theory]
    [MemberData(nameof(Rows))]
    public void Serialize_IntoSpanOfExactlyLength_WritesEveryByte(string row) => s_rows[row].AssertExactSpan();

    [Theory]
    [MemberData(nameof(Rows))]
    public void StaticSize_WithEveryStructShape_IsNotAboveTheBytesWritten(string row) => s_rows[row].AssertStaticSize();

    [Theory]
    [MemberData(nameof(Rows))]
    public void Deserialize_WithEveryStructShape_GivesTheValuesBack(string row) => s_rows[row].AssertRoundTrip();

    [Theory]
    [MemberData(nameof(Rows))]
    public void Length_WithEveryStructShape_AllocatesNothing(string row) => s_rows[row].AssertLengthAllocatesNothing();

    private interface IRow
    {
        void AssertLength();
        void AssertExactSpan();
        void AssertStaticSize();
        void AssertRoundTrip();
        void AssertLengthAllocatesNothing();
    }

    private sealed class Row<TPacket> : IRow
        where TPacket : PacketBase<TPacket>, IPacketStaticOpcode, new()
    {
        private readonly Func<TPacket> _create;
        private readonly Func<TPacket, object?> _read;

        private Row(Func<TPacket> create, Func<TPacket, object?> read)
        {
            _create = create;
            _read = read;
        }

        public static IRow Of(Func<TPacket> create, Func<TPacket, object?> read) => new Row<TPacket>(create, read);

        public void AssertLength()
        {
            TPacket packet = _create();

            Assert.Equal(packet.Serialize().Length, packet.Length);
        }

        public void AssertExactSpan()
        {
            TPacket packet = _create();
            byte[] buffer = new byte[packet.Length];

            Assert.Equal(buffer.Length, packet.Serialize(buffer));
        }

        public void AssertStaticSize()
        {
            int written = _create().Serialize().Length;

            Assert.InRange(PacketSchema<TPacket>.StaticSize, 1, written);
        }

        public void AssertRoundTrip()
        {
            TPacket packet = _create();

            using TPacket copy = PacketBase<TPacket>.Deserialize(packet.Serialize());

            Assert.NotNull(copy);
            Assert.Equal(_read(packet), _read(copy));
        }

        public void AssertLengthAllocatesNothing()
        {
            TPacket packet = _create();
            _ = packet.Length;

            long before = GC.GetAllocatedBytesForCurrentThread();
            _ = packet.Length;

            Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        }
    }

    private static TArray Sequence<TArray, TItem>(TItem first, TItem second, TItem last = default)
        where TArray : struct
        where TItem : struct
    {
        TArray array = default;
        Span<TItem> items = MemoryMarshal.CreateSpan(
            ref Unsafe.As<TArray, TItem>(ref array), Unsafe.SizeOf<TArray>() / Unsafe.SizeOf<TItem>());
        items[0] = first;
        items[1] = second;
        items[^1] = last;
        return array;
    }

    private static TArray Pair<TArray, TItem>(TItem first, TItem second)
        where TArray : struct
        where TItem : struct
        => Sequence<TArray, TItem>(first, second);

    private static Holed Holes(int seed) => new() { A = (byte)seed, B = seed + 1 };
}
