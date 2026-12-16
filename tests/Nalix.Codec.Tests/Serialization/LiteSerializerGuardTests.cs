// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Tests.Serialization;

public sealed class LiteSerializerGuardTests
{
    [Fact]
    public void Deserialize_EmptyBuffer_ThrowsSerializationFailureException()
    {
        byte[] empty = [];
        int dummy = default;

        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize(empty, ref dummy));
    }

    [Fact]
    public void SerializeToProvidedBuffer_NullBuffer_ThrowsArgumentNullException()
    {
        int value = 123;
        _ = Assert.Throws<ArgumentNullException>(() => LiteSerializer.Serialize(in value, null!));
    }

    [Fact]
    public void RoundTrip_WithExtendedPrimitivesAndReadOnlyCollections_PreservesValues()
    {
        Half expectedHalf = (Half)12.5f;
        Half actualHalf = LiteSerializer.Deserialize<Half>(LiteSerializer.Serialize(in expectedHalf), out _);
        Assert.Equal(expectedHalf, actualHalf);

        Int128 expectedI128 = new(unchecked((long)0x1122334455667788L), 0x99AABBCCDDEEFF00UL);
        Int128 actualI128 = LiteSerializer.Deserialize<Int128>(LiteSerializer.Serialize(in expectedI128), out _);
        Assert.Equal(expectedI128, actualI128);

        UInt128 expectedU128 = new(0xFEDCBA9876543210UL, 0x0123456789ABCDEFUL);
        UInt128 actualU128 = LiteSerializer.Deserialize<UInt128>(LiteSerializer.Serialize(in expectedU128), out _);
        Assert.Equal(expectedU128, actualU128);

        System.Collections.Generic.IReadOnlyList<int> roList = [10, 20, 30, 40];
        System.Collections.Generic.IReadOnlyList<int>? roRoundTrip = LiteSerializer.Deserialize<System.Collections.Generic.IReadOnlyList<int>>(
            LiteSerializer.Serialize(roList), out _);
        Assert.NotNull(roRoundTrip);
        Assert.Equal([10, 20, 30, 40], roRoundTrip);

        System.Collections.Immutable.ImmutableArray<int> imm = [7, 8, 9];
        System.Collections.Immutable.ImmutableArray<int> immRoundTrip = LiteSerializer.Deserialize<System.Collections.Immutable.ImmutableArray<int>>(
            LiteSerializer.Serialize(imm), out _);
        Assert.Equal([7, 8, 9], immRoundTrip);
    }

    [Fact]
    public void CollectionGuard_TruncatedElementPayload_RejectsOversizedClaim()
    {
        // Claim 10 strings (minimum 4 bytes length prefix each = 40 bytes), but provide only 15 trailing bytes.
        // Previously a 1-byte/element guard allowed 15 >= 10 and preallocated or failed later.
        byte[] crafted = new byte[4 + 15];
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(crafted, 10);

        _ = Assert.Throws<Nalix.Abstractions.Exceptions.SerializationFailureException>(
            () => LiteSerializer.Deserialize<System.Collections.Generic.List<string>>(crafted, out _));
    }

    [Fact]
    public void Deserialize_ExceedingMaxDeserializationDepth_ThrowsAndResetsThreadDepth()
    {
        Nalix.Codec.Serialization.FormatterProvider.Register<DepthNode>(new DepthNodeFormatter());

        DepthNode shallow = BuildChain(10);
        byte[] shallowBytes = LiteSerializer.Serialize(shallow);
        DepthNode? shallowResult = LiteSerializer.Deserialize<DepthNode>(shallowBytes, out _);
        Assert.Equal(10, CountChain(shallowResult));

        DepthNode tooDeep = BuildChain(270);
        byte[] tooDeepBytes = LiteSerializer.Serialize(tooDeep);
        _ = Assert.Throws<Nalix.Abstractions.Exceptions.SerializationFailureException>(
            () => LiteSerializer.Deserialize<DepthNode>(tooDeepBytes, out _));

        // Ensure thread-local depth returns cleanly to 0 after depth failure.
        DepthNode? recovered = LiteSerializer.Deserialize<DepthNode>(shallowBytes, out _);
        Assert.Equal(10, CountChain(recovered));
    }

    [Fact]
    public void CollectionFormatters_NullEmptyFillTruncatedAndMaxDepth_HandledSafely()
    {
        // Null & Empty round-trips
        Assert.Null(LiteSerializer.Deserialize<System.Collections.Generic.Stack<int>?>(
            LiteSerializer.Serialize<System.Collections.Generic.Stack<int>?>(null), out _));
        Assert.Empty(LiteSerializer.Deserialize<System.Collections.Generic.Stack<int>>(
            LiteSerializer.Serialize(new System.Collections.Generic.Stack<int>()), out _)!);

        Assert.Null(LiteSerializer.Deserialize<System.Collections.Generic.HashSet<int>?>(
            LiteSerializer.Serialize<System.Collections.Generic.HashSet<int>?>(null), out _));
        Assert.Empty(LiteSerializer.Deserialize<System.Collections.Generic.HashSet<int>>(
            LiteSerializer.Serialize(new System.Collections.Generic.HashSet<int>()), out _)!);

        Assert.Null(LiteSerializer.Deserialize<System.Collections.Generic.Queue<int>?>(
            LiteSerializer.Serialize<System.Collections.Generic.Queue<int>?>(null), out _));
        Assert.Empty(LiteSerializer.Deserialize<System.Collections.Generic.Queue<int>>(
            LiteSerializer.Serialize(new System.Collections.Generic.Queue<int>()), out _)!);

        Assert.Null(LiteSerializer.Deserialize<System.Collections.Generic.Dictionary<int, string>?>(
            LiteSerializer.Serialize<System.Collections.Generic.Dictionary<int, string>?>(null), out _));
        Assert.Empty(LiteSerializer.Deserialize<System.Collections.Generic.Dictionary<int, string>>(
            LiteSerializer.Serialize(new System.Collections.Generic.Dictionary<int, string>()), out _)!);

        Assert.Null(LiteSerializer.Deserialize<System.Collections.Generic.IReadOnlyList<int>?>(
            LiteSerializer.Serialize<System.Collections.Generic.IReadOnlyList<int>?>(null), out _));
        Assert.Empty(LiteSerializer.Deserialize<System.Collections.Generic.IReadOnlyList<int>>(
            LiteSerializer.Serialize<System.Collections.Generic.IReadOnlyList<int>>([]), out _)!);

        System.Collections.Immutable.ImmutableArray<int> defaultImm = default;
        Assert.True(LiteSerializer.Deserialize<System.Collections.Immutable.ImmutableArray<int>>(
            LiteSerializer.Serialize(in defaultImm), out _).IsDefault);
        System.Collections.Immutable.ImmutableArray<int> emptyImm = [];
        Assert.Empty(LiteSerializer.Deserialize<System.Collections.Immutable.ImmutableArray<int>>(
            LiteSerializer.Serialize(in emptyImm), out _));

        // Nullable collections & Nullable<T>
        int? nullInt = null;
        int? someInt = 42;
        Assert.Null(LiteSerializer.Deserialize<int?>(LiteSerializer.Serialize(in nullInt), out _));
        Assert.Equal(42, LiteSerializer.Deserialize<int?>(LiteSerializer.Serialize(in someInt), out _));

        System.Collections.Generic.List<int?> nullableList = [1, null, 3];
        Assert.Equal(nullableList, LiteSerializer.Deserialize<System.Collections.Generic.List<int?>>(
            LiteSerializer.Serialize(nullableList), out _));
        int?[] nullableArr = [null, 7, null];
        Assert.Equal(nullableArr, LiteSerializer.Deserialize<int?[]>(LiteSerializer.Serialize(nullableArr), out _));

        // Non-empty Fill() paths on Stack, HashSet, Queue, Dictionary, ReferenceList, NullableList
        VerifyFill(new System.Collections.Generic.Stack<int>([1, 2, 3]), new System.Collections.Generic.Stack<int>([99]));
        VerifyFill(new System.Collections.Generic.HashSet<int>([4, 5, 6]), new System.Collections.Generic.HashSet<int>([99]));
        VerifyFill(new System.Collections.Generic.Queue<int>([7, 8, 9]), new System.Collections.Generic.Queue<int>([99]));
        VerifyFill(
            new System.Collections.Generic.Dictionary<int, string> { [1] = "a", [2] = "b" },
            new System.Collections.Generic.Dictionary<int, string> { [9] = "z" });
        VerifyFill(new System.Collections.Generic.List<string>(["x", "y"]), new System.Collections.Generic.List<string>(["old"]));
        VerifyFill(new System.Collections.Generic.List<int?>([10, null, 20]), new System.Collections.Generic.List<int?>([99]));

        // Truncated count guard across all collections
        byte[] crafted = new byte[4 + 8];
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(crafted, 100);
        AssertTruncatedRejected<System.Collections.Generic.Stack<int>>(crafted);
        AssertTruncatedRejected<System.Collections.Generic.HashSet<int>>(crafted);
        AssertTruncatedRejected<System.Collections.Generic.Queue<int>>(crafted);
        AssertTruncatedRejected<System.Collections.Generic.Dictionary<int, string>>(crafted);
        AssertTruncatedRejected<System.Collections.Generic.List<string>>(crafted);
        AssertTruncatedRejected<string[]>(crafted);
        AssertTruncatedRejected<System.Collections.Generic.IReadOnlyList<int>>(crafted);
        AssertTruncatedRejected<System.Collections.Immutable.ImmutableArray<int>>(crafted);
        AssertTruncatedRejected<System.Collections.Generic.List<int?>>(crafted);
        AssertTruncatedRejected<int?[]>(crafted);

        // MaxDeserializationDepth rejection on every collection & fillable formatter
        byte[] emptyPayload = [0, 0, 0, 0];
        VerifyMaxDepthBlocked(emptyPayload, new System.Collections.Generic.Stack<int>());
        VerifyMaxDepthBlocked(emptyPayload, new System.Collections.Generic.HashSet<int>());
        VerifyMaxDepthBlocked(emptyPayload, new System.Collections.Generic.Queue<int>());
        VerifyMaxDepthBlocked(emptyPayload, new System.Collections.Generic.Dictionary<int, string>());
        VerifyMaxDepthBlocked(emptyPayload, new System.Collections.Generic.List<string>());
        VerifyMaxDepthBlocked(emptyPayload, Array.Empty<string>());
        VerifyMaxDepthBlocked<System.Collections.Generic.IReadOnlyList<int>>(emptyPayload, null);
        VerifyMaxDepthBlocked<System.Collections.Immutable.ImmutableArray<int>>(emptyPayload, default);
        VerifyMaxDepthBlocked<int?>([1, 0, 0, 0, 0], null);
    }

    private static void VerifyFill<T>(T source, T destination)
    {
        byte[] bytes = LiteSerializer.Serialize(in source);
        Nalix.Environment.Memory.DataReader reader = new Nalix.Environment.Memory.DataReader(bytes);
        Nalix.Codec.Serialization.IFillableFormatter<T> fillable = (Nalix.Codec.Serialization.IFillableFormatter<T>) Nalix.Codec.Serialization.FormatterProvider.Get<T>();
        fillable.Fill(ref reader, destination);
        Assert.False(reader.IsFailed);

        // Also cover Fill with empty & null payloads
        byte[] emptyBytes = LiteSerializer.Serialize(Activator.CreateInstance<T>());
        Nalix.Environment.Memory.DataReader emptyReader = new Nalix.Environment.Memory.DataReader(emptyBytes);
        fillable.Fill(ref emptyReader, destination);

        T? nullSource = default;
        byte[] nullBytes = LiteSerializer.Serialize(in nullSource);
        Nalix.Environment.Memory.DataReader nullReader = new Nalix.Environment.Memory.DataReader(nullBytes);
        fillable.Fill(ref nullReader, destination);
    }

    private static void AssertTruncatedRejected<T>(byte[] crafted)
    {
        _ = Assert.ThrowsAny<Nalix.Abstractions.Exceptions.SerializationFailureException>(
            () => LiteSerializer.Deserialize<T>(crafted, out _));

        if (Nalix.Codec.Serialization.FormatterProvider.Get<T>() is Nalix.Codec.Serialization.IFillableFormatter<T> fillable)
        {
            Nalix.Environment.Memory.DataReader r = new Nalix.Environment.Memory.DataReader(crafted);
            try
            {
                fillable.Fill(ref r, Activator.CreateInstance<T>());
                Assert.True(r.IsFailed);
            }
            catch (Nalix.Abstractions.Exceptions.SerializationFailureException)
            {
                // DataReader throws on premature EOF inside element/flag read.
            }
        }
    }

    private static void VerifyMaxDepthBlocked<T>(byte[] payload, T? existing)
    {
        Nalix.Environment.Memory.DataReader probe = new Nalix.Environment.Memory.DataReader(payload);
        int entered = 0;
        try
        {
            while (entered < 1024 && Nalix.Codec.Serialization.FormatterProvider.EnterReadDepth(ref probe))
            {
                entered++;
            }

            Nalix.Environment.Memory.DataReader reader = new Nalix.Environment.Memory.DataReader(payload);
            _ = Nalix.Codec.Serialization.FormatterProvider.Get<T>().Deserialize(ref reader);
            Assert.True(reader.IsFailed);

            if (existing is not null &&
                Nalix.Codec.Serialization.FormatterProvider.Get<T>() is Nalix.Codec.Serialization.IFillableFormatter<T> fillable)
            {
                Nalix.Environment.Memory.DataReader fillReader = new Nalix.Environment.Memory.DataReader(payload);
                fillable.Fill(ref fillReader, existing);
                Assert.True(fillReader.IsFailed);
            }
        }
        finally
        {
            while (entered-- > 0)
            {
                Nalix.Codec.Serialization.FormatterProvider.ExitReadDepth();
            }
        }
    }

    private static DepthNode BuildChain(int depth)
    {
        DepthNode current = new();
        for (int i = 1; i < depth; i++)
        {
            current = new DepthNode { Child = current };
        }
        return current;
    }

    private static int CountChain(DepthNode? node)
    {
        int count = 0;
        while (node is not null)
        {
            count++;
            node = node.Child;
        }
        return count;
    }

    private sealed class DepthNode
    {
        public DepthNode? Child { get; set; }
    }

    private sealed class DepthNodeFormatter : Nalix.Codec.Serialization.IFormatter<DepthNode>
    {
        public void Serialize(ref Nalix.Environment.Memory.DataWriter writer, in DepthNode value)
        {
            if (value.Child is null)
            {
                writer.Write((byte)0);
                return;
            }

            writer.Write((byte)1);
            DepthNode child = value.Child;
            Nalix.Codec.Serialization.FormatterProvider.Get<DepthNode>().Serialize(ref writer, in child);
        }

        public DepthNode Deserialize(ref Nalix.Environment.Memory.DataReader reader)
        {
            if (!Nalix.Codec.Serialization.FormatterProvider.EnterReadDepth(ref reader))
            {
                return null!;
            }

            try
            {
                byte hasChild = Nalix.Codec.Extensions.DataReaderExtensions.ReadByte(ref reader);
                return hasChild == 0
                    ? new DepthNode()
                    : new DepthNode { Child = Nalix.Codec.Serialization.FormatterProvider.Get<DepthNode>().Deserialize(ref reader) };
            }
            finally
            {
                Nalix.Codec.Serialization.FormatterProvider.ExitReadDepth();
            }
        }
    }

    private struct Vec3Struct
    {
        public float X;
        public float Y;
        public float Z;
    }

    [Fact]
    public void Serialize_WithDecimalAndInvalidFlags_MatchesWireFormatAndPoisonsReader()
    {
        decimal sample = -123456.78901234m;
        byte[] topLevelBytes = LiteSerializer.Serialize(in sample);

        Nalix.Environment.Memory.DataWriter writer = new Nalix.Environment.Memory.DataWriter(32);
        Nalix.Codec.Serialization.FormatterProvider.Get<decimal>().Serialize(ref writer, in sample);
        byte[] formatterBytes = writer.ToArray();

        Assert.Equal(formatterBytes, topLevelBytes);
        Assert.Equal(sample, LiteSerializer.Deserialize<decimal>(formatterBytes, out _));

        byte[] invalidFlags = new byte[16];
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(invalidFlags.AsSpan(12, 4), unchecked((int)0x7FFFFFFF));
        _ = Assert.Throws<Nalix.Abstractions.Exceptions.SerializationFailureException>(
            () => LiteSerializer.Deserialize<decimal>(invalidFlags, out _));
    }

    [Fact]
    public void DateTimeOffset_Serialize_ZeroesPaddingAndRejectsCorruptOffset()
    {
        DateTimeOffset dto = new(2026, 6, 15, 10, 30, 45, TimeSpan.FromHours(7));
        byte[] bytes1 = LiteSerializer.Serialize(in dto);
        Assert.Equal(16, bytes1.Length);
        // Bytes 10..15 must be deterministic zeros (no leaked CLR struct padding).
        Assert.Equal([0, 0, 0, 0, 0, 0], bytes1[10..16]);
        Assert.Equal(dto, LiteSerializer.Deserialize<DateTimeOffset>(bytes1, out _));

        byte[] badOffset = new byte[16];
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(badOffset.AsSpan(0, 8), dto.UtcTicks);
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(badOffset.AsSpan(8, 2), 999);
        _ = Assert.Throws<Nalix.Abstractions.Exceptions.SerializationFailureException>(
            () => LiteSerializer.Deserialize<DateTimeOffset>(badOffset, out _));
    }

    [Fact]
    public void Deserialize_TemporalValuesOutOfRange_ThrowsSerializationFailureException()
    {
        byte[] dateTimeTicks = BitConverter.GetBytes(0x3FFF_FFFF_FFFF_FFFFUL);
        byte[] dateOnlyNegative = BitConverter.GetBytes(-1);
        byte[] dateOnlyTooLarge = BitConverter.GetBytes(int.MaxValue);
        byte[] timeOnlyTicks = BitConverter.GetBytes(TimeSpan.TicksPerDay);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<DateTime>(dateTimeTicks, out _));
        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<DateOnly>(dateOnlyNegative, out _));
        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<DateOnly>(dateOnlyTooLarge, out _));
        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<TimeOnly>(timeOnlyTicks, out _));
    }

    [Fact]
    public void Deserialize_TemporalCollectionWithOutOfRangeElement_ThrowsSerializationFailureException()
    {
        DateTime[] values = [DateTime.UnixEpoch, DateTime.UnixEpoch];
        byte[] arrayBytes = LiteSerializer.Serialize(in values);
        System.Collections.Generic.List<DateTime> list = [.. values];
        byte[] listBytes = LiteSerializer.Serialize(in list);

        // Each payload is a 4-byte count followed by the raw 8-byte elements; corrupt the second element.
        global::System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(arrayBytes.AsSpan(12, 8), ulong.MaxValue);
        global::System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(listBytes.AsSpan(12, 8), ulong.MaxValue);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<DateTime[]>(arrayBytes, out _));
        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<System.Collections.Generic.List<DateTime>>(listBytes, out _));
    }

    [Fact]
    public void RoundTrip_TemporalValuesAtBounds_PreservesValuesAndWireFormat()
    {
        DateTime local = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Local);
        byte[] dateTimeBytes = LiteSerializer.Serialize(in local);
        Assert.Equal(BitConverter.GetBytes((ulong)local.Ticks | (2UL << 62)), dateTimeBytes); // raw ticks plus the Local kind bits
        DateTime readLocal = LiteSerializer.Deserialize<DateTime>(dateTimeBytes, out _);
        Assert.Equal(local, readLocal);
        Assert.Equal(DateTimeKind.Local, readLocal.Kind);

        DateOnly[] days = [DateOnly.MinValue, DateOnly.MaxValue];
        Assert.Equal(days, LiteSerializer.Deserialize<DateOnly[]>(LiteSerializer.Serialize(in days), out _));

        System.Collections.Generic.List<TimeOnly> times = [TimeOnly.MinValue, TimeOnly.MaxValue];
        Assert.Equal(times, LiteSerializer.Deserialize<System.Collections.Generic.List<TimeOnly>>(LiteSerializer.Serialize(in times), out _));
    }

    [Fact]
    public void Serialize_TopLevelNullableDecimal_MatchesFormatterWireFormat()
    {
        decimal? sample = -123456.78901234m;
        Nalix.Environment.Memory.DataWriter writer = new Nalix.Environment.Memory.DataWriter(32);
        Nalix.Codec.Serialization.FormatterProvider.Get<decimal?>().Serialize(ref writer, in sample);
        byte[] formatterBytes = writer.ToArray();
        writer.Dispose();

        byte[] topLevelBytes = LiteSerializer.Serialize(in sample);

        Assert.Equal(formatterBytes, topLevelBytes);
        Assert.Equal(sample, LiteSerializer.Deserialize<decimal?>(topLevelBytes, out _));
        Assert.Null(LiteSerializer.Deserialize<decimal?>(LiteSerializer.Serialize<decimal?>(null), out _));
    }

    [Fact]
    public void Serialize_TopLevelNullableDateTimeOffset_MatchesFormatterWireFormat()
    {
        DateTimeOffset? sample = new DateTimeOffset(2026, 6, 15, 10, 30, 45, TimeSpan.FromHours(7));
        Nalix.Environment.Memory.DataWriter writer = new Nalix.Environment.Memory.DataWriter(32);
        Nalix.Codec.Serialization.FormatterProvider.Get<DateTimeOffset?>().Serialize(ref writer, in sample);
        byte[] formatterBytes = writer.ToArray();
        writer.Dispose();

        byte[] topLevelBytes = LiteSerializer.Serialize(in sample);

        Assert.Equal(formatterBytes, topLevelBytes);
        Assert.Equal(sample, LiteSerializer.Deserialize<DateTimeOffset?>(topLevelBytes, out _));
    }

    [Fact]
    public void Deserialize_TopLevelNullableDecimalWithInvalidFlags_ThrowsSerializationFailureException()
    {
        byte[] payload = new byte[24];
        payload.AsSpan().Fill(0x7F);
        payload[0] = 1;

        _ = Assert.Throws<SerializationFailureException>(
            () => LiteSerializer.Deserialize<decimal?>(payload, out _));
    }

    [Fact]
    public void Deserialize_TopLevelNullableDateTimeOffsetWithInvalidPresenceByte_ThrowsSerializationFailureException()
    {
        byte[] payload = new byte[24];
        payload[0] = 2;

        _ = Assert.Throws<SerializationFailureException>(
            () => LiteSerializer.Deserialize<DateTimeOffset?>(payload, out _));
    }

    [Fact]
    public void UnmanagedFormatter_Custom12ByteAnd32ByteStructs_RoundTrip()
    {
        Nalix.Codec.Serialization.FormatterProvider.RegisterAllFormatters<Vec3Struct>();
        Nalix.Codec.Serialization.FormatterProvider.RegisterAllFormatters<Nalix.Abstractions.Primitives.Bytes32>();

        Vec3Struct vec = new() { X = 1.5f, Y = -2.25f, Z = 9.75f };
        Nalix.Environment.Memory.DataWriter w1 = new Nalix.Environment.Memory.DataWriter(16);
        Nalix.Codec.Serialization.FormatterProvider.Get<Vec3Struct>().Serialize(ref w1, in vec);
        Vec3Struct roundVec = LiteSerializer.Deserialize<Vec3Struct>(w1.ToArray(), out _);
        Assert.Equal(vec.X, roundVec.X);
        Assert.Equal(vec.Y, roundVec.Y);
        Assert.Equal(vec.Z, roundVec.Z);

        byte[] raw = new byte[32];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(i + 10);
        }
        Nalix.Abstractions.Primitives.Bytes32 key = new(raw);
        Nalix.Environment.Memory.DataWriter w2 = new Nalix.Environment.Memory.DataWriter(32);
        Nalix.Codec.Serialization.FormatterProvider.Get<Nalix.Abstractions.Primitives.Bytes32>().Serialize(ref w2, in key);
        Nalix.Abstractions.Primitives.Bytes32 roundKey = LiteSerializer.Deserialize<Nalix.Abstractions.Primitives.Bytes32>(w2.ToArray(), out _);
        Assert.Equal(key, roundKey);
    }

    [Fact]
    public void DictionaryFormatter_CraftedNullStringKey_ThrowsSerializationFailure()
    {
        // Encodes Dictionary<string, string> with count=1, key length = -1 (null), value length = 0.
        byte[] crafted = new byte[12];
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(crafted.AsSpan(0, 4), 1);
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(crafted.AsSpan(4, 4), Nalix.Abstractions.Serialization.SerializerBounds.Null);
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(crafted.AsSpan(8, 4), 0);

        _ = Assert.Throws<Nalix.Abstractions.Exceptions.SerializationFailureException>(
            () => LiteSerializer.Deserialize<System.Collections.Generic.Dictionary<string, string>>(crafted, out _));

        Nalix.Environment.Memory.DataReader reader = new Nalix.Environment.Memory.DataReader(crafted);
        System.Collections.Generic.Dictionary<string, string> dict = new System.Collections.Generic.Dictionary<string, string>();
        ((Nalix.Codec.Serialization.IFillableFormatter<System.Collections.Generic.Dictionary<string, string>>)
            Nalix.Codec.Serialization.FormatterProvider.Get<System.Collections.Generic.Dictionary<string, string>>())
            .Fill(ref reader, dict);
        Assert.True(reader.IsFailed);
    }

    [Fact]
    public void NullableListAndValueTuple_ExceedingMaxDepth_FailsReader()
    {
        byte[] listPayload = [0, 0, 0, 0];
        byte[] tuplePayload2 = [1, 0, 0, 0, 2, 0, 0, 0];
        byte[] tuplePayload3 = new byte[12];
        byte[] tuplePayload4 = new byte[16];
        byte[] tuplePayload5 = new byte[20];
        VerifyMaxDepthBlocked(listPayload, new System.Collections.Generic.List<int?>());
        VerifyMaxDepthBlocked<(int, int)>(tuplePayload2, (0, 0));
        VerifyMaxDepthBlocked<(int, int, int)>(tuplePayload3, (0, 0, 0));
        VerifyMaxDepthBlocked<(int, int, int, int)>(tuplePayload4, (0, 0, 0, 0));
        VerifyMaxDepthBlocked<(int, int, int, int, int)>(tuplePayload5, (0, 0, 0, 0, 0));
    }

    [Fact]
    public void ValueTupleFormatter_Arities2To5_RoundTripAndRejectEveryTruncationBoundary()
    {
        (int, int) t2 = (10, 20);
        Assert.Equal(t2, LiteSerializer.Deserialize<(int, int)>(LiteSerializer.Serialize(in t2), out _));

        (int, int, int) t3 = (10, 20, 30);
        Assert.Equal(t3, LiteSerializer.Deserialize<(int, int, int)>(LiteSerializer.Serialize(in t3), out _));

        (int, int, int, int) t4 = (10, 20, 30, 40);
        Assert.Equal(t4, LiteSerializer.Deserialize<(int, int, int, int)>(LiteSerializer.Serialize(in t4), out _));

        (int, int, int, int, int) t5 = (10, 20, 30, 40, 50);
        Assert.Equal(t5, LiteSerializer.Deserialize<(int, int, int, int, int)>(LiteSerializer.Serialize(in t5), out _));

        // Cover every intermediate element truncation boundary for arities 2..5
        AssertTruncatedRejected<(int, int)>(new byte[2]);
        AssertTruncatedRejected<(int, int)>(new byte[6]);

        AssertTruncatedRejected<(int, int, int)>(new byte[2]);
        AssertTruncatedRejected<(int, int, int)>(new byte[6]);
        AssertTruncatedRejected<(int, int, int)>(new byte[10]);

        AssertTruncatedRejected<(int, int, int, int)>(new byte[2]);
        AssertTruncatedRejected<(int, int, int, int)>(new byte[6]);
        AssertTruncatedRejected<(int, int, int, int)>(new byte[10]);
        AssertTruncatedRejected<(int, int, int, int)>(new byte[14]);

        AssertTruncatedRejected<(int, int, int, int, int)>(new byte[2]);
        AssertTruncatedRejected<(int, int, int, int, int)>(new byte[6]);
        AssertTruncatedRejected<(int, int, int, int, int)>(new byte[10]);
        AssertTruncatedRejected<(int, int, int, int, int)>(new byte[14]);
        AssertTruncatedRejected<(int, int, int, int, int)>(new byte[18]);
    }

    [Fact]
    public void RoundTrip_WithNullableValueListAndCorruptPayloads_BehavesAsExpected()
    {
        System.Collections.Generic.List<int?> mixed = new System.Collections.Generic.List<int?> { 11, null, 22 };
        byte[] bytes = LiteSerializer.Serialize(in mixed);
        Assert.Equal(mixed, LiteSerializer.Deserialize<System.Collections.Generic.List<int?>>(bytes, out _));

        System.Collections.Generic.List<int?> dest = new System.Collections.Generic.List<int?> { 99 };
        VerifyFill(mixed, dest);
        Assert.Equal(mixed, LiteSerializer.Deserialize<System.Collections.Generic.List<int?>>(bytes, out _));

        // Invalid nullable flag (2) must poison reader on both Deserialize and Fill
        byte[] invalidFlag = [1, 0, 0, 0, 2];
        AssertTruncatedRejected<System.Collections.Generic.List<int?>>(invalidFlag);

        // Truncated element after flag=1 (missing 4-byte int)
        byte[] truncatedElement = [1, 0, 0, 0, 1, 0xAA];
        AssertTruncatedRejected<System.Collections.Generic.List<int?>>(truncatedElement);

        // Insufficient bytes for length * sizeof(byte)
        byte[] oversizedLength = [20, 0, 0, 0, 0];
        AssertTruncatedRejected<System.Collections.Generic.List<int?>>(oversizedLength);
    }

    [Fact]
    public void DictionaryFormatter_TruncatedKeyPayload_FailsDeserializeAndFill()
    {
        // Encodes Dictionary<int, int> with count = 1 (passes CollectionGuard: 1 * 8 <= 8),
        // followed by corrupted payload or string key with truncated key bytes.
        // For Dictionary<string, int>, count = 1, MinSerializedSize<string>()=4 + <int>()=4 => 8 bytes after count:
        // count=1 (4B) + string length=20 (4B) + 4 garbage bytes -> fails reading key before value.
        byte[] truncatedStringKey = new byte[12];
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(truncatedStringKey.AsSpan(0, 4), 1);
        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(truncatedStringKey.AsSpan(4, 4), 20);
        AssertTruncatedRejected<System.Collections.Generic.Dictionary<string, int>>(truncatedStringKey);
    }
}

















