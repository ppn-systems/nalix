// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Serialization;
using Nalix.Codec.Tests.TestSupport;

namespace Nalix.Codec.Tests.Serialization;

public sealed class LiteSerializerEmptyPayloadTests
{
    [Fact]
    public void Serialize_ObjectWithNoSerializedMembers_ProducesEmptyPayload()
    {
        byte[] bytes = LiteSerializer.Serialize(EmptyPayloadObject.Create());

        Assert.Empty(bytes);
    }

    [Fact]
    public void Deserialize_ArrayRefOverloadWithEmptyPayloadObject_RoundTrips()
    {
        byte[] bytes = LiteSerializer.Serialize(EmptyPayloadObject.Create());
        EmptyPayloadObject output = null!;

        int read = LiteSerializer.Deserialize(bytes, ref output);

        Assert.Equal(0, read);
        Assert.NotNull(output);
    }

    [Fact]
    public void Deserialize_ArrayOutOverloadWithEmptyPayloadObject_RoundTrips()
    {
        byte[] bytes = LiteSerializer.Serialize(EmptyPayloadObject.Create());

        EmptyPayloadObject? output = LiteSerializer.Deserialize<EmptyPayloadObject>(bytes, out int read);

        Assert.Equal(0, read);
        Assert.NotNull(output);
    }

    [Fact]
    public void Deserialize_MemoryOverloadsWithEmptyPayloadObject_RoundTrip()
    {
        ReadOnlyMemory<byte> bytes = LiteSerializer.Serialize(EmptyPayloadObject.Create());
        EmptyPayloadObject byRef = null!;

        int readByRef = LiteSerializer.Deserialize(bytes, ref byRef);
        EmptyPayloadObject? byOut = LiteSerializer.Deserialize<EmptyPayloadObject>(bytes, out int readByOut);

        Assert.Equal(0, readByRef);
        Assert.NotNull(byRef);
        Assert.Equal(0, readByOut);
        Assert.NotNull(byOut);
    }

    [Fact]
    public void Deserialize_SpanOverloadsWithEmptyPayloadObject_RoundTrip()
    {
        byte[] bytes = LiteSerializer.Serialize(EmptyPayloadObject.Create());
        EmptyPayloadObject byRef = null!;

        int readByRef = LiteSerializer.Deserialize((ReadOnlySpan<byte>)bytes, ref byRef);
        EmptyPayloadObject? byOut = LiteSerializer.Deserialize<EmptyPayloadObject>((ReadOnlySpan<byte>)bytes, out int readByOut);

        Assert.Equal(0, readByRef);
        Assert.NotNull(byRef);
        Assert.Equal(0, readByOut);
        Assert.NotNull(byOut);
    }

    [Fact]
    public void Fill_EmptyPayloadIntoExistingEmptyPayloadObject_ReadsZeroBytes()
    {
        byte[] bytes = LiteSerializer.Serialize(EmptyPayloadObject.Create());
        EmptyPayloadObject target = EmptyPayloadObject.Create();

        int read = LiteSerializer.Fill(bytes, ref target);

        Assert.Equal(0, read);
        Assert.NotNull(target);
    }

    [Fact]
    public void Deserialize_EmptyBufferForObjectThatNeedsBytes_ThrowsSerializationFailureException()
    {
        byte[] empty = [];
        TestObject byRef = null!;

        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize(empty, ref byRef));
        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize<TestObject>(empty, out _));
        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize<TestObject>((ReadOnlySpan<byte>)empty, out _));
        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize<TestObject>((ReadOnlyMemory<byte>)empty, out _));
    }

    [Fact]
    public void Fill_EmptyBufferForObjectThatNeedsBytes_ThrowsSerializationFailureException()
    {
        byte[] empty = [];
        TestObject target = TestObject.Create();

        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Fill(empty, ref target));
    }

    [Fact]
    public void Deserialize_EmptyBufferForStringOrCollection_ThrowsSerializationFailureException()
    {
        byte[] empty = [];
        string? text = null;
        List<int>? list = null;

        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize(empty, ref text));
        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize(empty, ref list));
    }

    [Fact]
    public void Deserialize_EmptySpanForUnmanagedValue_ThrowsSerializationFailureException()
    {
        byte[] empty = [];
        int byRef = 0;

        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize((ReadOnlySpan<byte>)empty, ref byRef));
        _ = Assert.ThrowsAny<SerializationFailureException>(() => LiteSerializer.Deserialize<int>((ReadOnlySpan<byte>)empty, out _));
    }
}
