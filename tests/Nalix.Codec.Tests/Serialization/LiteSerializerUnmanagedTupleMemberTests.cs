// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Tests.Serialization;

public sealed partial class LiteSerializerUnmanagedTupleMemberTests
{
    [Fact]
    public void Deserialize_WhenNullableUnmanagedTupleMemberHasValue_RoundTripsTheValue()
    {
        NullableUnmanagedTupleHolder input = new() { Pair = (7, -3), Wide = (200, long.MinValue) };

        NullableUnmanagedTupleHolder? output = LiteSerializer.Deserialize<NullableUnmanagedTupleHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.Equal((7, -3), output.Pair);
        Assert.Equal(((byte)200, long.MinValue), output.Wide);
    }

    [Fact]
    public void Deserialize_WhenNullableUnmanagedTupleMemberIsNull_RoundTripsNull()
    {
        NullableUnmanagedTupleHolder input = new() { Pair = null, Wide = null };

        NullableUnmanagedTupleHolder? output = LiteSerializer.Deserialize<NullableUnmanagedTupleHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.Null(output.Pair);
        Assert.Null(output.Wide);
    }

    [Fact]
    public void Deserialize_WhenCollectionsOfUnmanagedTuplesMembers_RoundTripTheItems()
    {
        UnmanagedTupleCollectionHolder input = new()
        {
            List = [(1, 2L), (255, long.MaxValue)],
            Array = [(-1, 0.5)],
            Map = new Dictionary<int, (byte, long)> { [4] = (9, 10L) },
        };

        UnmanagedTupleCollectionHolder? output = LiteSerializer.Deserialize<UnmanagedTupleCollectionHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.Equal(input.List, output.List);
        Assert.Equal(input.Array, output.Array);
        Assert.Equal(((byte)9, 10L), output.Map![4]);
    }

    [GenerateFormatter]
    public sealed partial class NullableUnmanagedTupleHolder
    {
        [SerializeOrder(0)]
        public (int, int)? Pair { get; set; }

        [SerializeOrder(1)]
        public (byte, long)? Wide { get; set; }

        public static NullableUnmanagedTupleHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class UnmanagedTupleCollectionHolder
    {
        [SerializeOrder(0)]
        public List<(byte, long)>? List { get; set; }

        [SerializeOrder(1)]
        public (short, double)[]? Array { get; set; }

        [SerializeOrder(2)]
        public Dictionary<int, (byte, long)>? Map { get; set; }

        public static UnmanagedTupleCollectionHolder Create() => new();
    }
}
