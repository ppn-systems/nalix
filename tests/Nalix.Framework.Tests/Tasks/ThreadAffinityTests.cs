// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Framework.Tasks;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed class ThreadAffinityTests
{
    [Theory]
    [InlineData(0, 0, 1UL)]
    [InlineData(63, 0, 1UL << 63)]
    [InlineData(64, 1, 1UL)]
    [InlineData(130, 2, 1UL << 2)]
    public void BuildMask_ForCore_SetsOnlyThatCoresBit(int coreIndex, int expectedWord, ulong expectedBits)
    {
        ulong[] mask = ThreadAffinity.BuildMask(coreIndex);

        // One bit per core, 64 cores per word: core 64 must not wrap around to core 0.
        Assert.Equal(expectedWord + 1, mask.Length);
        for (int i = 0; i < mask.Length; i++)
        {
            Assert.Equal(i == expectedWord ? expectedBits : 0UL, mask[i]);
        }
    }

    [Fact]
    public void BuildMask_WhenCoreIsNegative_ThrowsArgumentOutOfRangeException()
        => _ = Assert.Throws<ArgumentOutOfRangeException>(() => ThreadAffinity.BuildMask(-1));
}
