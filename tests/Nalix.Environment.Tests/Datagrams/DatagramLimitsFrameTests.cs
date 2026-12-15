// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Environment.Datagrams;

using Nalix.Environment.Tests.TestSupport;

namespace Nalix.Environment.Tests.Datagrams;

/// <summary>
/// The LIMITS frame carries budgets as 62-bit varints; budgets are longs.
/// </summary>
public sealed class DatagramLimitsFrameTests
{
    [Fact]
    public void RaiseReceiveLimits_WhenBudgetExceedsVarIntRange_KeepsPollingAndDeliversMessages()
    {
        using NetworkEmulator net = new(seed: 7);
        Assert.True(net.RunUntil(() => net.Client.State == DatagramEngineState.Established && net.Server.State == DatagramEngineState.Established));

        // long.MaxValue is inside the ValueRange of ReceiveBufferBytes, so "no practical limit" is a valid budget.
        net.Server.RaiseReceiveLimits(new DatagramPeerLimits(long.MaxValue, long.MaxValue));
        Assert.True(net.Client.TrySend(new byte[64], DeliveryMethod.ReliableOrdered, 0, 0, net.Now));
        Assert.True(net.Server.TrySend(new byte[64], DeliveryMethod.ReliableOrdered, 0, 0, net.Now));

        Exception? error = Record.Exception(() => net.RunUntil(() => net.ServerHandler.Messages.Count == 1 && net.ClientHandler.Messages.Count == 1));

        Assert.Null(error);
        Assert.Single(net.ServerHandler.Messages);
        Assert.Single(net.ClientHandler.Messages);
    }
}
