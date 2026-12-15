// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Identity;
using Nalix.Framework.Identifiers;
using Xunit;

namespace Nalix.Framework.Tests.Identifiers;

public sealed class SnowflakeValidationTests
{
    [Fact]
    public void NewId_WhenMachineIdExceedsTenBitRange_ThrowsArgumentOutOfRangeException()
    {
        _ = Assert.Throws<ArgumentOutOfRangeException>(
            () => Snowflake.NewId(SnowflakeType.System, 1024));
    }
}
