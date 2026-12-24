// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Linq;
using System.Text;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Options;
using Nalix.Codec.Serialization.Formatters.Primitives;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization.Formatters.Primitives;

[Collection(TestCollections.SerializationLimits)]
public sealed class StringFormatterScrubTests
{
    [Theory]
    [InlineData("secret", 6)]
    [InlineData("\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9", 20)]
    public void Serialize_WhenStringExceedsMaxLength_ThrowsAndLeavesNoEncodedBytesBehind(string value, int byteCount)
    {
        // Sixteen bytes hold all of the first value and only a part of the second.
        byte[] buffer = new byte[16];
        SerializationOptions options = ConfigurationManager.Instance.Get<SerializationOptions>();
        int previous = options.MaxStringLength;
        options.MaxStringLength = 4;
        try
        {
            SerializationFailureException ex = Assert.Throws<SerializationFailureException>(() => Serialize(buffer, value));

            Assert.Equal($"String encoded size {byteCount} exceeds the allowed limit of 4 (Config: Serialization.MaxStringLength)", ex.Message);
            Assert.Equal(new byte[16], buffer);
        }
        finally
        {
            options.MaxStringLength = previous;
        }
    }

    [Fact]
    public void Serialize_WhenStringOverflowsFixedBuffer_ThrowsInternalErrorException() =>
        Assert.ThrowsAny<InternalErrorException>(() => Serialize(new byte[16], new string('\u00e9', 10)));

    [Theory]
    [InlineData("\u00e9")]
    [InlineData("\ud83d\ude80")]
    [InlineData("a\ud800")]
    public void Serialize_WhenStringOutgrowsRentedWriter_WritesTheBytesOfEncodingUtf8(string unit)
    {
        // Enough chars to be tried in place, too many bytes to fit: the writer grows in the middle of the string.
        DataWriter writer = new(64);
        try
        {
            string value = string.Concat(Enumerable.Repeat(unit, (writer.FreeBuffer.Length - sizeof(int)) / unit.Length));
            byte[] utf8 = Encoding.UTF8.GetBytes(value);

            new StringFormatter().Serialize(ref writer, value);

            Assert.Equal([.. BitConverter.GetBytes(utf8.Length), .. utf8], writer.ToArray());
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void Serialize(byte[] buffer, string value)
    {
        DataWriter writer = new(buffer);
        new StringFormatter().Serialize(ref writer, value);
    }
}
