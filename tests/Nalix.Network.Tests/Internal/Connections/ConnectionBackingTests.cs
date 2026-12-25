// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using FluentAssertions;
using Nalix.Network.Internal.Connections;
using Xunit;

namespace Nalix.Network.Tests.Internal.Connections;

public sealed class ConnectionBackingTests
{
    [Fact]
    public void Initialize_AfterReturnToPool_HandsOutFromBothLocalPools()
    {
        ConnectionBacking backing = new();
        backing.Initialize();
        backing.ResetForPool();
        backing.Initialize();

        _ = backing.ArgsPool.Acquire().Should().NotBeNull();
        _ = backing.ContextPool.Acquire().Should().NotBeNull();
    }
}
