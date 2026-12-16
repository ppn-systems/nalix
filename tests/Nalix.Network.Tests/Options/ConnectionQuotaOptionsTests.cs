// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Network.Options;
using Xunit;

namespace Nalix.Network.Tests.Options;

public sealed class ConnectionQuotaOptionsTests
{
    [Fact]
    public void Validate_WithDefaultValues_AcceptsDefaults()
    {
        ConnectionQuotaOptions options = new();

        options.Validate();

        Assert.Equal(10, options.MaxConnectionsPerIpAddress);
        Assert.Equal(10, options.MaxConnectionsPerWindow);
    }

    [Fact]
    public void Validate_WhenAdaptivePowMinDifficultyAboveMax_ThrowsValidationException()
    {
        // Each value is inside the [0, 32] attribute range, but the pair is inverted: the guard would then lower the
        // difficulty as load rises and never report IsUnderAttack, so adaptive PoW would never be demanded.
        ConnectionQuotaOptions options = new()
        {
            AdaptivePowMinDifficulty = 24,
            AdaptivePowMaxDifficulty = 12
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Fact]
    public void Validate_WhenAdaptivePowMinDifficultyEqualsMax_DoesNotThrow()
    {
        ConnectionQuotaOptions options = new()
        {
            AdaptivePowMinDifficulty = 16,
            AdaptivePowMaxDifficulty = 16
        };

        options.Validate();
    }
}
