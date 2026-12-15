// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Linq;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Options;

using Nalix.Environment.Tests.TestSupport;

namespace Nalix.Environment.Tests.Datagrams;

/// <summary>
/// Reliable ordered messages queued at different priorities on one channel share the peer's channel budget.
/// </summary>
public sealed class DatagramOrderedPriorityTests
{
    [Fact]
    public void ReliableOrdered_WhenLaterHigherPriorityMessagesFillChannelBudget_StillDeliversEveryMessage()
    {
        // A small channel budget: four 900-byte messages fit, five do not.
        DatagramEngineOptions options = new()
        {
            MaxMessageSize = 1000,
            ChannelReceiveBufferBytes = 4000,
            ReceiveBufferBytes = 8000,
            SendQueueBytesPerChannel = 100_000,
        };

        using NetworkEmulator net = new(seed: 5, options, options);
        Assert.True(net.RunUntil(() => net.Client.State == DatagramEngineState.Established && net.Server.State == DatagramEngineState.Established));

        // The first message is queued at the lowest priority, the later ones on the same channel at the highest.
        Assert.True(net.Client.TrySend(Message(0, 900), DeliveryMethod.ReliableOrdered, 0, priority: 0, net.Now));
        for (int i = 1; i <= 6; i++)
        {
            Assert.True(net.Client.TrySend(Message(i, 900), DeliveryMethod.ReliableOrdered, 0, priority: 7, net.Now));
        }

        Assert.True(net.RunUntil(() => net.ServerHandler.Messages.Count == 7, 30_000_000), $"delivered {net.ServerHandler.Messages.Count} of 7");
        Assert.Equal(Enumerable.Range(0, 7), net.ServerHandler.Messages.Select(m => BinaryPrimitives.ReadInt32LittleEndian(m.Data)));
    }

    private static byte[] Message(int index, int size)
    {
        byte[] message = new byte[Math.Max(size, 4)];
        BinaryPrimitives.WriteInt32LittleEndian(message, index);
        return message;
    }
}
