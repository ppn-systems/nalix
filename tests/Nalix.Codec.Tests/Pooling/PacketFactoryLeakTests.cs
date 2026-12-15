// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.Pooling;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Serialization;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Xunit;

namespace Nalix.Codec.Tests.Pooling;

[Collection(TestCollections.PooledBufferScrub)]
public sealed class PacketFactoryLeakTests
{
    [Fact]
    public void Deserialize_WhenInstanceIsRented_KeepsRentedInstance()
    {
        // 1. Setup
        ObjectPoolManager poolManager = InstanceManager.Instance.GetOrCreateInstance<ObjectPoolManager>();

        // Ensure Control is registered in the pool
        using PacketScope<Control> initialLease = PacketFactory<Control>.Acquire();
        Control? initialInstance = initialLease.Value;

        // Create a dummy buffer for Handshake
        byte[] buffer = new byte[256];
        // We need a valid header for Control
        // Magic for Control is computed from its name.
        // But we can just use LiteSerializer to serialize one first.
        initialInstance.Initialize(ControlType.PING, 55, PacketFlags.SYSTEM, ProtocolReason.NONE);
        int length = LiteSerializer.Serialize(initialInstance, buffer);

        // 2. The Test
        using PacketScope<Control> testLease = PacketFactory<Control>.Acquire();
        Control? testInstance = testLease.Value;
        Control? originalReference = testInstance;

        // This is what PacketBase.Deserialize does:
        Control? refToInstance = testInstance;
        int bytesRead = LiteSerializer.Deserialize(buffer.AsSpan(0, length), ref refToInstance);

        // 3. Verification
        Assert.True(bytesRead > 0);
        // If this fails, it means LiteSerializer replaced the instance instead of filling it.
        Assert.Same(originalReference, refToInstance);
    }
}
