// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Options;
using Nalix.Codec.Serialization;
using Nalix.Codec.Serialization.Formatters.Primitives;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization.Formatters.Primitives;

[Collection(TestCollections.SerializationLimits)]
public sealed class StringArrayFormatterTests
{
    [Fact]
    public void SerializeDeserialize_WhenElementCountExceedsMaxStringLength_RoundTripsArray()
    {
        string[] input = ["a", "b", "c", "d", "e", "f", "g", "h"];

        string[] decoded = WithLimits(maxArrayLength: 64, maxStringLength: 4, () => RoundTrip(input));

        Assert.Equal(input, decoded);
    }

    [Fact]
    public void Deserialize_WhenElementCountExceedsMaxStringLength_ReturnsArray()
    {
        string[] input = ["a", "b", "c", "d", "e", "f", "g", "h"];
        byte[] encoded = Encode(input);

        (string[] decoded, bool failed) = WithLimits(maxArrayLength: 64, maxStringLength: 4, () =>
        {
            DataReader reader = new(encoded);
            string[] result = new StringArrayFormatter().Deserialize(ref reader);
            return (result, reader.IsFailed);
        });

        Assert.False(failed);
        Assert.Equal(input, decoded);
    }

    [Fact]
    public void Deserialize_WhenElementCountExceedsMaxArrayLength_FailsReader()
    {
        string[] input = ["a", "b", "c", "d", "e", "f", "g", "h"];
        byte[] encoded = Encode(input);

        (string[] decoded, bool failed) = WithLimits(maxArrayLength: 4, maxStringLength: 64, () =>
        {
            DataReader reader = new(encoded);
            string[] result = new StringArrayFormatter().Deserialize(ref reader);
            return (result, reader.IsFailed);
        });

        Assert.Null(decoded);
        Assert.True(failed);
    }

    [Fact]
    public void ProviderFormatter_ForStringArray_IsTheStringArrayFormatter()
    {
        // string[] fields and values go through the provider's formatter, so the limits above only
        // apply in practice when it is this formatter.
        Assert.IsType<StringArrayFormatter>(FormatterProvider.Get<string[]>());
    }

    [Fact]
    public void LiteSerializerSerialize_WhenElementCountExceedsMaxArrayLength_Throws()
    {
        string[] input = ["a", "b", "c", "d", "e", "f", "g", "h"];

        // Every reader with this limit rejects the payload, so the writer refuses to produce it.
        _ = Assert.Throws<SerializationFailureException>(() =>
            WithLimits(maxArrayLength: 4, maxStringLength: 64, () => LiteSerializer.Serialize(input)));
    }

    [Fact]
    public void LiteSerializer_WhenElementCountExceedsMaxStringLength_RoundTripsArray()
    {
        string[] input = ["a", "b", "c", "d", "e", "f", "g", "h"];

        string[]? decoded = WithLimits(maxArrayLength: 64, maxStringLength: 4, () =>
            LiteSerializer.Deserialize<string[]>(LiteSerializer.Serialize(input), out _));

        Assert.Equal(input, decoded);
    }

    private static string[] RoundTrip(string[] input)
    {
        DataReader reader = new(Encode(input));
        return new StringArrayFormatter().Deserialize(ref reader);
    }

    private static byte[] Encode(string[] input)
    {
        DataWriter writer = new(64);
        try
        {
            new StringArrayFormatter().Serialize(ref writer, input);
            return writer.ToArray();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static TResult WithLimits<TResult>(int maxArrayLength, int maxStringLength, Func<TResult> action)
    {
        SerializationOptions options = ConfigurationManager.Instance.Get<SerializationOptions>();
        int previousArray = options.MaxArrayLength;
        int previousString = options.MaxStringLength;
        options.MaxArrayLength = maxArrayLength;
        options.MaxStringLength = maxStringLength;
        try
        {
            return action();
        }
        finally
        {
            options.MaxArrayLength = previousArray;
            options.MaxStringLength = previousString;
        }
    }
}
