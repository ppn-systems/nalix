// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Tests.Serialization;

public sealed partial class LiteSerializerNullableMemberTests
{
    [Fact]
    public void Deserialize_WhenNullableGeneratedStructMemberHasValue_RoundTripsTheValue()
    {
        NullableStructHolder input = new() { Maybe = new GeneratedPoint { X = 1, Y = 2 } };

        NullableStructHolder? output = LiteSerializer.Deserialize<NullableStructHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.NotNull(output.Maybe);
        Assert.Equal(1, output.Maybe.Value.X);
        Assert.Equal(2, output.Maybe.Value.Y);
    }

    [Fact]
    public void Deserialize_WhenNullableGeneratedStructMemberIsNull_RoundTripsNull()
    {
        NullableStructHolder input = new() { Maybe = null };

        NullableStructHolder? output = LiteSerializer.Deserialize<NullableStructHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.Null(output.Maybe);
    }

    [Fact]
    public void Deserialize_WhenNullableTupleMemberHasValue_RoundTripsTheValue()
    {
        NullableTupleHolder input = new() { Pair = (7, "abc") };

        NullableTupleHolder? output = LiteSerializer.Deserialize<NullableTupleHolder>(LiteSerializer.Serialize(input), out _);

        Assert.NotNull(output);
        Assert.Equal((7, "abc"), output.Pair);
    }

    [GenerateFormatter]
    public partial struct GeneratedPoint
    {
        public int X;
        public int Y;
    }

    [GenerateFormatter]
    public sealed partial class NullableStructHolder
    {
        public GeneratedPoint? Maybe { get; set; }

        public static NullableStructHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class NullableTupleHolder
    {
        public (int, string)? Pair { get; set; }

        public static NullableTupleHolder Create() => new();
    }
}
