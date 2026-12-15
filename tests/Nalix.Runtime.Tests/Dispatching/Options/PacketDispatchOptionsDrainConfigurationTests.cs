// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Environment.Configuration;
using Nalix.Runtime.Options;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching.Options;

[Collection(TestCollections.ProcessWideServices)]
public sealed class PacketDispatchOptionsDrainConfigurationTests
{
    [Fact]
    public void Drain_WhenPacketDrainOptionsConfigured_UsesConfiguredValues()
    {
        PacketDrainOptions configured = ConfigurationManager.Instance.Get<PacketDrainOptions>();
        int originalCount = configured.Count;
        int originalMinDrain = configured.MinDrainPerWake;

        try
        {
            configured.Count = 3;
            configured.MinDrainPerWake = 128;

            PacketDispatchOptions<TestPacket> options = new();

            Assert.Equal(3, options.Drain.Count);
            Assert.Equal(128, options.Drain.MinDrainPerWake);
        }
        finally
        {
            configured.Count = originalCount;
            configured.MinDrainPerWake = originalMinDrain;
        }
    }

    [Fact]
    public void WithDispatchLoopCount_WithDrainConfigured_PreservesDrainOptions()
    {
        PacketDrainOptions configured = ConfigurationManager.Instance.Get<PacketDrainOptions>();
        int originalCount = configured.Count;

        PacketDispatchOptions<TestPacket> options = new();
        _ = options.WithDispatchLoopCount(originalCount == 7 ? 6 : 7);

        Assert.Equal(originalCount, configured.Count);
        Assert.NotSame(configured, options.Drain);
    }
}
