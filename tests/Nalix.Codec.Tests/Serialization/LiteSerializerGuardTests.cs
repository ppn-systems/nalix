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
    public void ExtendedPrimitivesAndReadOnlyCollections_RoundTripCorrectly()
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
        var reader = new Nalix.Environment.Memory.DataReader(bytes);
        var fillable = (Nalix.Codec.Serialization.IFillableFormatter<T>)Nalix.Codec.Serialization.FormatterProvider.Get<T>();
        fillable.Fill(ref reader, destination);
        Assert.False(reader.IsFailed);

        // Also cover Fill with empty & null payloads
        byte[] emptyBytes = LiteSerializer.Serialize(Activator.CreateInstance<T>());
        var emptyReader = new Nalix.Environment.Memory.DataReader(emptyBytes);
        fillable.Fill(ref emptyReader, destination);

        T? nullSource = default;
        byte[] nullBytes = LiteSerializer.Serialize(in nullSource);
        var nullReader = new Nalix.Environment.Memory.DataReader(nullBytes);
        fillable.Fill(ref nullReader, destination);
    }

    private static void AssertTruncatedRejected<T>(byte[] crafted)
    {
        _ = Assert.Throws<Nalix.Abstractions.Exceptions.SerializationFailureException>(
            () => LiteSerializer.Deserialize<T>(crafted, out _));

        if (Nalix.Codec.Serialization.FormatterProvider.Get<T>() is Nalix.Codec.Serialization.IFillableFormatter<T> fillable)
        {
            var r = new Nalix.Environment.Memory.DataReader(crafted);
            fillable.Fill(ref r, Activator.CreateInstance<T>());
            Assert.True(r.IsFailed);
        }
    }

    private static void VerifyMaxDepthBlocked<T>(byte[] payload, T? existing)
    {
        var probe = new Nalix.Environment.Memory.DataReader(payload);
        int entered = 0;
        try
        {
            while (entered < 1024 && Nalix.Codec.Serialization.FormatterProvider.EnterReadDepth(ref probe))
            {
                entered++;
            }

            var reader = new Nalix.Environment.Memory.DataReader(payload);
            _ = Nalix.Codec.Serialization.FormatterProvider.Get<T>().Deserialize(ref reader);
            Assert.True(reader.IsFailed);

            if (existing is not null &&
                Nalix.Codec.Serialization.FormatterProvider.Get<T>() is Nalix.Codec.Serialization.IFillableFormatter<T> fillable)
            {
                var fillReader = new Nalix.Environment.Memory.DataReader(payload);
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
}

















