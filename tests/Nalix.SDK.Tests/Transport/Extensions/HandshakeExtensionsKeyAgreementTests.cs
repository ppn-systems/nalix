// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security.Asymmetric;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed class HandshakeExtensionsKeyAgreementTests
{
    [Fact]
    public async Task HandshakeAsync_WhenChallengeKeyIsLowOrderPoint_ThrowsNetworkException()
    {
        EnsureRegistry();

        using RaisableFakeSession session = new();
        session.Options.ServerPublicKey = X25519.GenerateKeyPair().PublicKey.ToString();

        SessionChallenge challenge = new();
        challenge.Initialize(LowOrderPoint(), Filled(0x11), Filled(0x22));
        session.SetNextPacket(challenge);

        Task handshake = session.HandshakeAsync(TestContext.Current.CancellationToken).AsTask();
        session.RaiseMessage();

        NetworkException error = await Assert.ThrowsAsync<NetworkException>(() => handshake);
        Assert.Contains("key agreement failed", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandshakeAsync_WhenPinnedServerKeyIsLowOrderPoint_ThrowsNetworkException()
    {
        EnsureRegistry();

        using RaisableFakeSession session = new();
        session.Options.ServerPublicKey = LowOrderPoint().ToString();

        SessionChallenge challenge = new();
        challenge.Initialize(X25519.GenerateKeyPair().PublicKey, Filled(0x11), Filled(0x22));
        session.SetNextPacket(challenge);

        Task handshake = session.HandshakeAsync(TestContext.Current.CancellationToken).AsTask();
        session.RaiseMessage();

        NetworkException error = await Assert.ThrowsAsync<NetworkException>(() => handshake);
        Assert.Contains("key agreement failed", error.Message, StringComparison.Ordinal);
    }

    private static void EnsureRegistry()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    // u = 1 is a point of order 4: every clamped scalar maps it to the identity, an all-zero shared secret.
    private static Bytes32 LowOrderPoint()
    {
        byte[] bytes = new byte[Bytes32.Size];
        bytes[0] = 1;
        return new Bytes32(bytes);
    }

    private static Bytes32 Filled(byte value)
    {
        byte[] bytes = new byte[Bytes32.Size];
        Array.Fill(bytes, value);
        return new Bytes32(bytes);
    }
}
