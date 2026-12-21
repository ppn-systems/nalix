// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Threading;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Datagrams.Reliability;
using Nalix.Environment.Fragments;
using Nalix.Environment.Options;
using Xunit;

namespace Nalix.Environment.Tests.Datagrams;

/// <summary>
/// A fragmented message whose one chunk is lost keeps receiving its later chunks, which the receiver holds until the
/// retransmission arrives. Those held chunks are activity on the message, so it must not time out meanwhile.
/// </summary>
public sealed class ReliableReceiverFragmentTimeoutTests
{
    private const int TimeoutMs = 1000;
    private const int GapMs = 300;
    private const ushort TotalChunks = 6;

    [Theory]
    [InlineData(DeliveryMethod.ReliableOrdered)]
    [InlineData(DeliveryMethod.ReliableUnordered)]
    public void OnMessage_WhenLostChunkArrivesAfterTimeoutButLaterChunksKeptArriving_DeliversTheMessage(DeliveryMethod method)
    {
        using ReliableReceiver receiver = new(new DatagramEngineOptions { FragmentTimeoutMs = TimeoutMs });
        List<ReliableReceiver.Delivery> deliveries = [];
        try
        {
            Assert.Equal(DatagramCloseCode.NoError, Send(receiver, method, 0, deliveries));

            // Chunk 1 is lost; chunks 2..5 arrive every GapMs, so the message is never idle for TimeoutMs.
            for (ushort index = 2; index < TotalChunks; index++)
            {
                Thread.Sleep(GapMs);
                Assert.Equal(DatagramCloseCode.NoError, Send(receiver, method, index, deliveries));
                receiver.EvictExpired();
            }

            // The retransmission of chunk 1 comes more than TimeoutMs after chunk 0 was assembled.
            Thread.Sleep(GapMs);
            receiver.EvictExpired();
            DatagramCloseCode code = Send(receiver, method, 1, deliveries);

            // Ordered used to close with ProtocolViolation; unordered dropped the message and kept its bytes held.
            Assert.Equal(DatagramCloseCode.NoError, code);
            Assert.Single(deliveries);
            Assert.Equal(0, receiver.HeldBytes);
        }
        finally
        {
            foreach (ReliableReceiver.Delivery delivery in deliveries)
            {
                delivery.Message.Dispose();
            }
        }
    }

    private static DatagramCloseCode Send(ReliableReceiver receiver, DeliveryMethod method, ushort chunkIndex, List<ReliableReceiver.Delivery> deliveries)
    {
        byte[] chunk = new byte[FragmentHeader.WireSize + 100];
        new FragmentHeader(streamId: 77, chunkIndex: chunkIndex, totalChunks: TotalChunks, isLast: chunkIndex == TotalChunks - 1).WriteTo(chunk);

        // Each chunk is its own reliable message: unordered by reliable index, ordered by order index.
        return method == DeliveryMethod.ReliableOrdered
            ? receiver.OnMessage(0, method, 0, chunkIndex, chunk, deliveries)
            : receiver.OnMessage(0, method, chunkIndex, 0, chunk, deliveries);
    }
}
