// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Tests.Serialization;

public sealed partial class LiteSerializerTupleMemberTests
{
    [Fact]
    public void Deserialize_WhenTupleWithStringIsNotPrebuilt_RoundTripsTheValue()
    {
        StringTupleHolder input = new() { Triple = (1, 2.5, "x"), Quad = ("a", 2L, "b", 'c') };

        StringTupleHolder? output = LiteSerializer.Deserialize<StringTupleHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.Equal((1, 2.5, "x"), output.Triple);
        Assert.Equal(("a", 2L, "b", 'c'), output.Quad);
    }

    [Fact]
    public void Deserialize_WhenTupleStringItemIsNull_RoundTripsNull()
    {
        StringTupleHolder input = new() { Triple = (1, 2.5, null!), Quad = (null!, 0L, "b", 'c') };

        StringTupleHolder? output = LiteSerializer.Deserialize<StringTupleHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.Null(output.Triple.Item3);
        Assert.Null(output.Quad.Item1);
        Assert.Equal("b", output.Quad.Item3);
    }

    [GenerateFormatter]
    public sealed partial class StringTupleHolder
    {
        [SerializeOrder(0)]
        public (int, double, string) Triple { get; set; }

        [SerializeOrder(1)]
        public (string, long, string, char) Quad { get; set; }

        public static StringTupleHolder Create() => new();
    }
}
