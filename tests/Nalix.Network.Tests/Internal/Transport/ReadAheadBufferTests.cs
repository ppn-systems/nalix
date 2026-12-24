// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Network.Internal.Transport;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

[Collection(TestCollections.NetworkConfig)]
public sealed class ReadAheadBufferTests
{
    [Fact]
    public void Close_WhenAReadIsRunning_LeavesTheBufferToTheReader()
    {
        using SpyBufferPool pool = SpyBufferPool.Install();
        ReadAheadBuffer buffer = default;
        _ = buffer.TryEnter();
        _ = buffer.Rent();
        buffer.Commit(10);

        buffer.Close();
        int duringRead = pool.Outstanding;
        buffer.Exit();

        Assert.Equal(1, duringRead);
        Assert.Equal(0, pool.Outstanding);
    }

    [Fact]
    public void TryEnter_AfterClose_ReturnsFalse()
    {
        ReadAheadBuffer buffer = default;

        buffer.Close();

        Assert.False(buffer.TryEnter());
    }
}
