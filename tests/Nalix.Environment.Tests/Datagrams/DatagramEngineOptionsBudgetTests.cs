// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Environment.Options;
using Xunit;

using Nalix.Environment.Tests.TestSupport;

namespace Nalix.Environment.Tests.Datagrams;

public sealed class DatagramEngineOptionsBudgetTests
{
    [Theory]
    [InlineData(1024 * 1024)]
    [InlineData(4 * 1024 * 1024)]
    public void Validate_WhenBudgetIsSmallestAccepted_LetsAMaxSizeReliableMessageBeQueued(int maxMessageSize)
    {
        long budget = SmallestAcceptedChannelBudget(maxMessageSize);
        DatagramEngineOptions server = new()
        {
            MaxMessageSize = maxMessageSize,
            ChannelReceiveBufferBytes = budget,
            ReceiveBufferBytes = budget,
            SendQueueBytesPerChannel = Math.Max(budget, maxMessageSize)
        };
        DatagramEngineOptions client = new()
        {
            MaxMessageSize = maxMessageSize,
            ChannelReceiveBufferBytes = budget,
            ReceiveBufferBytes = budget,
            SendQueueBytesPerChannel = Math.Max(budget, maxMessageSize)
        };

        using NetworkEmulator net = new(seed: 5, client, server);

        Assert.True(
            net.Client.TrySend(new byte[maxMessageSize], DeliveryMethod.ReliableOrdered, 0, 0, net.Now),
            "options that pass Validate must let a message of MaxMessageSize fit the peer's channel budget");
    }

    [Fact]
    public void Validate_WhenChannelBudgetLeavesOnly64KiBForChunkOverhead_ThrowsForOneMiBMessages()
    {
        DatagramEngineOptions options = new()
        {
            MaxMessageSize = 1024 * 1024,
            ChannelReceiveBufferBytes = (1024 * 1024) + 65_536,
            ReceiveBufferBytes = (1024 * 1024) + 65_536
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    private static long SmallestAcceptedChannelBudget(int maxMessageSize)
    {
        long low = maxMessageSize;
        long high = (long)maxMessageSize * 2;

        Assert.True(Accepts(maxMessageSize, high));

        while (low < high)
        {
            long mid = low + ((high - low) / 2);
            if (Accepts(maxMessageSize, mid))
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        return low;
    }

    private static bool Accepts(int maxMessageSize, long budget)
    {
        DatagramEngineOptions options = new()
        {
            MaxMessageSize = maxMessageSize,
            ChannelReceiveBufferBytes = budget,
            ReceiveBufferBytes = budget,
            SendQueueBytesPerChannel = Math.Max(budget, maxMessageSize)
        };

        try
        {
            options.Validate();
            return true;
        }
        catch (ValidationException)
        {
            return false;
        }
    }
}
