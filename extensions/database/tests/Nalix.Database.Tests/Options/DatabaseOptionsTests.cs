// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Options;

namespace Nalix.Database.Tests.Options;

public sealed class DatabaseOptionsTests
{
    [Fact]
    public void PageSizeBytes_Default_ReturnsSixtyFourKilobytes()
    {
        DatabaseOptions options = new();

        options.Validate();

        Assert.Equal(65536, options.PageSizeBytes);
    }

    [Fact]
    public void Validate_WhenPageSizeIsNotPowerOfTwo_ThrowsArgumentOutOfRangeException()
    {
        DatabaseOptions options = new()
        {
            PageSizeBytes = 12345
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());
    }
}
