// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Tests.Serialization;

/// <summary>
/// A truncated payload must fail the read before the generated formatter runs a constructor or init accessor
/// that validates its arguments, so the caller sees a serialization failure instead of the user code's exception.
/// </summary>
public sealed class LiteSerializerValidatingConstructorTests
{
    [Fact]
    public void Deserialize_TruncatedPayloadForValidatingPositionalConstructor_ThrowsSerializationFailureException()
    {
        byte[] payload = LiteSerializer.Serialize(new ValidatedRangeRecord(5, 9));

        // Start (5) is read, End is missing and would reach the constructor as 0, which it rejects.
        byte[] truncated = payload[..^1];

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<ValidatedRangeRecord>(truncated, out _));
    }

    [Fact]
    public void TryDeserialize_TruncatedPayloadForValidatingPositionalConstructor_ReturnsFalse()
    {
        byte[] payload = LiteSerializer.Serialize(new ValidatedRangeRecord(5, 9));
        ValidatedRangeRecord value = null!;

        bool ok = LiteSerializer.TryDeserialize(payload.AsSpan(0, payload.Length - 1), ref value, out int bytesRead);

        Assert.False(ok);
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public void Deserialize_TruncatedPayloadForValidatingInitAccessor_ThrowsSerializationFailureException()
    {
        byte[] payload = LiteSerializer.Serialize(new ValidatedInitDto { Name = "abc", Count = 3 });

        // The Name length prefix claims 3 bytes but only 1 follows, so the string reads as null and the init accessor rejects it.
        byte[] truncated = payload[..5];

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<ValidatedInitDto>(truncated, out _));
    }

    [Fact]
    public void TryDeserialize_TruncatedPayloadForValidatingInitAccessor_ReturnsFalse()
    {
        byte[] payload = LiteSerializer.Serialize(new ValidatedInitDto { Name = "abc", Count = 3 });
        ValidatedInitDto value = null!;

        bool ok = LiteSerializer.TryDeserialize(payload.AsSpan(0, 5), ref value, out int bytesRead);

        Assert.False(ok);
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public void Deserialize_CompletePayloadForValidatingTypes_RoundTrips()
    {
        ValidatedRangeRecord? range = LiteSerializer.Deserialize<ValidatedRangeRecord>(
            LiteSerializer.Serialize(new ValidatedRangeRecord(5, 9)), out _);
        ValidatedInitDto? dto = LiteSerializer.Deserialize<ValidatedInitDto>(
            LiteSerializer.Serialize(new ValidatedInitDto { Name = "abc", Count = 3 }), out _);

        Assert.Equal(new ValidatedRangeRecord(5, 9), range);
        Assert.NotNull(dto);
        Assert.Equal("abc", dto.Name);
        Assert.Equal(3, dto.Count);
    }
}

[GenerateFormatter]
public sealed record ValidatedRangeRecord
{
    public ValidatedRangeRecord(int start, int end)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        this.Start = start;
        this.End = end;
    }

    [SerializeOrder(0)]
    public int Start { get; }

    [SerializeOrder(1)]
    public int End { get; }
}

[GenerateFormatter]
public sealed class ValidatedInitDto
{
    private readonly string _name = string.Empty;

    [SerializeOrder(0)]
    public required string Name
    {
        get => _name;
        init => _name = value ?? throw new ArgumentNullException(nameof(value));
    }

    [SerializeOrder(1)]
    public int Count { get; init; }
}
