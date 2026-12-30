// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Options;

namespace Nalix.Database.Tests.Options;

public sealed class DatabaseOptionsTests
{
    [Fact]
    public void Validate_WithDefaults_Succeeds()
    {
        DatabaseOptions options = new();

        options.Validate();

        Assert.Equal(1024, options.PageSlotCapacity);
        Assert.Equal(131072, options.WalBufferBytes);
        Assert.Equal(WalSyncMode.FlushPerCommit, options.SyncMode);
    }

    [Fact]
    public void Validate_WhenWalBufferBytesIsNotPowerOfTwo_ThrowsArgumentOutOfRangeException()
    {
        DatabaseOptions options = new()
        {
            WalBufferBytes = 12345
        };

        _ = Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());
    }

    [Fact]
    public void Validate_WhenPageSlotCapacityTooSmall_ThrowsArgumentOutOfRangeException()
    {
        DatabaseOptions options = new()
        {
            PageSlotCapacity = 16
        };

        _ = Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());
    }
}
