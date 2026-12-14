// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Framework.Memory.Objects;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed class CipherExtensionsPoolingTests
{
    [Fact]
    public async Task UpdateCipherAsync_WhenAckTimesOut_ReturnsTheRequestToThePool()
    {
        EnsureRegistry();
        IObjectPoolManager? previous = PacketRegistry.Manager;
        using ObjectPoolManager pools = new();
        PacketRegistry.Configure(pools);

        try
        {
            using RaisableFakeSession session = new();

            _ = await Assert.ThrowsAsync<TimeoutException>(
                () => session.UpdateCipherAsync(CipherSuiteType.Chacha20Poly1305, 100).AsTask());

            Assert.Equal(0L, (long)pools.GetTypeInfo<Control>()["Outstanding"]);
        }
        finally
        {
            PacketRegistry.Configure(previous);
        }
    }

    [Fact]
    public async Task UpdateCipherAsync_WhenAckArrives_ReturnsTheRequestAndTheAckToThePool()
    {
        EnsureRegistry();
        IObjectPoolManager? previous = PacketRegistry.Manager;
        using ObjectPoolManager pools = new();
        PacketRegistry.Configure(pools);

        try
        {
            using RaisableFakeSession session = new();
            Control ack = new();
            ack.Initialize(ControlType.CIPHER_UPDATE_ACK, sequenceId: 1);
            session.SetNextPacket(ack);

            Task update = session.UpdateCipherAsync(CipherSuiteType.Chacha20Poly1305, 5000).AsTask();
            session.RaiseMessage();
            await update;

            Assert.Equal(CipherSuiteType.Chacha20Poly1305, session.Options.Algorithm);
            Assert.Equal(0L, (long)pools.GetTypeInfo<Control>()["Outstanding"]);
        }
        finally
        {
            PacketRegistry.Configure(previous);
        }
    }

    private static void EnsureRegistry()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }
}
