// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Runtime.Options;
using Xunit;

namespace Nalix.Runtime.Tests.Options;

public sealed class TokenBucketOptionsTests
{
    [Fact]
    public void Validate_WhenShardCountIsNotPowerOfTwo_ThrowsValidationException()
    {
        TokenBucketOptions options = new()
        {
            ShardCount = 3
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Fact]
    public void Validate_WhenPartitionIsUndefined_ThrowsValidationException()
    {
        TokenBucketOptions options = new()
        {
            Partition = (RateLimitPartition)7
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1_000_001)]
    public void Validate_WhenAggregateMultiplierIsOutOfRange_ThrowsValidationException(int multiplier)
    {
        TokenBucketOptions options = new()
        {
            Partition = RateLimitPartition.Connection,
            EndpointAggregateMultiplier = multiplier
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Fact]
    public void Validate_WhenDefaults_KeepsEndpointPartitionWithoutAggregate()
    {
        TokenBucketOptions options = new();

        options.Validate();

        Assert.Equal(RateLimitPartition.Endpoint, options.Partition);
        Assert.Equal(0, options.EndpointAggregateMultiplier);
    }

    [Fact]
    public void Validate_WhenConnectionPartitionWithAggregate_Succeeds()
    {
        TokenBucketOptions options = new()
        {
            Partition = RateLimitPartition.Connection,
            EndpointAggregateMultiplier = 50
        };

        options.Validate();
    }
}
