// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Options;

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

    [Fact]
    public void RaiseReceiveLimits_WhenPeerUsesTheRaisedBudget_HoldsMessagesInsteadOfClosing()
    {
        static DatagramEngineOptions Small() => new()
        {
            MaxMessageSize = 1000,
            ChannelReceiveBufferBytes = 4000,
            ReceiveBufferBytes = 4000,
            SendQueueBytesPerChannel = 1_000_000,
        };

        using NetworkEmulator net = new(seed: 9, clientOptions: Small(), serverOptions: Small());
        Assert.True(net.RunUntil(() => net.Client.State == DatagramEngineState.Established && net.Server.State == DatagramEngineState.Established));

        net.Server.RaiseReceiveLimits(new DatagramPeerLimits(100_000, 100_000));
        _ = net.RunUntil(() => false, 2_000_000); // the LIMITS frame reaches the client

        // Losing the first message makes the server hold the next ones behind the gap, past the original 4000 bytes.
        bool dropped = false;
        net.Drop = (fromClient, data) => fromClient && data.Length > 900 && !dropped && (dropped = true);

        const int Count = 20;
        for (int i = 0; i < Count; i++)
        {
            byte[] message = new byte[900];
            message[0] = (byte)i;
            Assert.True(net.Client.TrySend(message, DeliveryMethod.ReliableOrdered, 0, 0, net.Now));
        }

        _ = net.RunUntil(() => net.ServerHandler.Messages.Count == Count || net.ServerHandler.Closed is not null, 60_000_000);

        // The advertised budget was raised but the one the receiver enforced was not, so it closed with FlowControlError.
        Assert.Null(net.ServerHandler.Closed);
        Assert.Equal(Count, net.ServerHandler.Messages.Count);
    }
}
