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

















