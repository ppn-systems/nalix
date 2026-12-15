// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Codec.Serialization;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization.Formatters.Primitives;

public sealed class UnmanagedFormatterTests
{
    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    [InlineData((byte)0xFF)]
    public void Deserialize_BoolFromNonZeroByte_ReturnsTrue(byte raw)
    {
        DataReader reader = new([raw]);

        bool value = FormatterProvider.Get<bool>().Deserialize(ref reader);

        Assert.False(reader.IsFailed);
        Assert.True(value.Equals(true));
        Assert.Equal(true.GetHashCode(), value.GetHashCode());
    }

    [Fact]
    public void Deserialize_BoolFromZeroByte_ReturnsFalse()
    {
        DataReader reader = new([0]);

        bool value = FormatterProvider.Get<bool>().Deserialize(ref reader);

        Assert.True(value.Equals(false));
    }

    [Fact]
    public void Deserialize_NullableBoolListWithNonCanonicalTrueByte_EqualsTrue()
    {
        byte[] payload = [.. BitConverter.GetBytes(1), 1, 2];

        List<bool?> values = LiteSerializer.Deserialize<List<bool?>>(payload, out _)!;

        Assert.Equal([true], values);
    }

    [Fact]
    public void Deserialize_BoolHashSetWithTwoEncodingsOfTrue_HoldsOneElement()
    {
        byte[] payload = [.. BitConverter.GetBytes(2), 1, 2];

        HashSet<bool> set = LiteSerializer.Deserialize<HashSet<bool>>(payload, out _)!;

        Assert.Equal([true], set);
    }
}
