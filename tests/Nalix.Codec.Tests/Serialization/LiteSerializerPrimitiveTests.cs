// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.Serialization;
using Nalix.Codec.Tests.TestSupport;

namespace Nalix.Codec.Tests.Serialization;

public sealed class LiteSerializerPrimitiveTests
{
    [Theory]
    [InlineData(123)]
    [InlineData(0)]
    [InlineData(-999)]
    public void SerializeDeserialize_Int32_RoundTripsValue(int input)
    {
        int output = LiteSerializerRoundTrip.RoundTrip(input);
        Assert.Equal(input, output);
    }

    [Theory]
    [InlineData((byte)2)]
    [InlineData((byte)0xFF)]
    public void Deserialize_BooleanFromNonCanonicalTrueByte_ReturnsTrue(byte raw)
    {
        bool fromOut = LiteSerializer.Deserialize<bool>(new byte[] { raw }, out int bytesRead);
        bool fromRef = false;
        _ = LiteSerializer.Deserialize(new byte[] { raw }, ref fromRef);

        Assert.Equal(1, bytesRead);
        Assert.True(fromOut.Equals(true));
        Assert.True(fromRef.Equals(true));
    }

    [Theory]
    [InlineData(3.14)]
    [InlineData(0.0)]
    [InlineData(-1.23)]
    public void SerializeDeserialize_Double_RoundTripsValue(double input)
    {
        double output = LiteSerializerRoundTrip.RoundTrip(input);
        Assert.Equal(input, output, precision: 5);
    }

    [Fact]
    public void SerializeDeserialize_Boolean_RoundTripsValue()
    {
        bool result = LiteSerializerRoundTrip.RoundTrip(true);
        Assert.True(result);
    }
}

















