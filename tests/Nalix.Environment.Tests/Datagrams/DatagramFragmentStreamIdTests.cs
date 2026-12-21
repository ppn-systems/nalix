// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Fragments;
using Nalix.Environment.Tests.TestSupport;
using Xunit;

namespace Nalix.Environment.Tests.Datagrams;

/// <summary>Runs alone: it advances the process-wide <see cref="FragmentStreamId"/> counter.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FragmentStreamIdCollection
{
    public const string Name = "FragmentStreamId";
}

[Collection(FragmentStreamIdCollection.Name)]
public sealed class DatagramFragmentStreamIdTests
{
    [Fact]
    public void Send_AfterTheProcessWideStreamIdCounterWraps_DoesNotReuseAnIdStillBeingReassembled()
    {
        using NetworkEmulator net = new(seed: 5);
        Assert.True(net.RunUntil(() => net.Client.State == DatagramEngineState.Established && net.Server.State == DatagramEngineState.Established));

        byte[] first = Payload(1, 3000); // three chunks
        byte[] second = Payload(2, 2000); // two chunks

        // On master the session takes its ids from the process-wide counter: find the id the first message gets.
        ushort peek = FragmentStreamId.Next();
        ushort firstId = peek == ushort.MaxValue ? (ushort)1 : (ushort)(peek + 1);
        ushort beforeFirst = firstId == 1 ? ushort.MaxValue : (ushort)(firstId - 1);

        Assert.True(net.Client.TrySend(first, DeliveryMethod.ReliableOrdered, 0, 0, net.Now));

        // 65,535 fragmented sends elsewhere in the process (other sessions, TCP) wrap the shared counter.
        while (FragmentStreamId.Next() != beforeFirst)
        {
        }

        Assert.True(net.Client.TrySend(second, DeliveryMethod.ReliableOrdered, 1, 0, net.Now));

        // Lose one chunk of the first message once, so it is still being reassembled when the second arrives.
        int large = 0;
        net.Drop = (fromClient, data) => fromClient && data.Length > 1100 && ++large == 2;

        bool done = net.RunUntil(() => net.ServerHandler.Messages.Count == 2 || net.ServerHandler.Closed is not null, 60_000_000);

        // The second message reused the first one's id and the server closed with ProtocolViolation.
        Assert.Null(net.ServerHandler.Closed);
        Assert.True(done);
        Assert.Equal(2, net.ServerHandler.Messages.Count);
    }

    private static byte[] Payload(int seed, int size)
    {
        byte[] payload = new byte[size];
        new System.Random(seed).NextBytes(payload);
        payload[(int)PacketHeaderOffset.Flags] = 0;
        return payload;
    }
}
