// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Asymmetric;
using Nalix.Framework.Memory.Objects;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed class HandshakeExtensionsPoolingTests
{
    [Fact]
    public async Task HandshakeAsync_WhenChallengeProofIsInvalid_ReturnsChallengeToPool()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        IObjectPoolManager? previous = PacketRegistry.Manager;
        using ObjectPoolManager pools = new();
        PacketRegistry.Configure(pools);

        try
        {
            using RaisableFakeSession session = new();
            session.Options.ServerPublicKey = X25519.GenerateKeyPair().PublicKey.ToString();

            SessionChallenge challenge = new();
            challenge.Initialize(X25519.GenerateKeyPair().PublicKey, Filled(0x11), Filled(0x22));
            session.SetNextPacket(challenge);

            Task handshake = session.HandshakeAsync(TestContext.Current.CancellationToken).AsTask();
            session.RaiseMessage();

            ServerIdentityException error = await Assert.ThrowsAsync<ServerIdentityException>(() => handshake);

            Assert.Contains("proof is invalid", error.Message, StringComparison.Ordinal);
            Assert.Equal(0L, (long)pools.GetTypeInfo<SessionChallenge>()["Outstanding"]);
        }
        finally
        {
            PacketRegistry.Configure(previous);
        }
    }

    [Fact]
    public async Task HandshakeAsync_WhenChallengeFollowsProofOfWorkDemand_ReturnsChallengeToPool()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        IObjectPoolManager? previous = PacketRegistry.Manager;
        using ObjectPoolManager pools = new();
        PacketRegistry.Configure(pools);

        try
        {
            using RaisableFakeSession session = new();
            session.Options.ServerPublicKey = X25519.GenerateKeyPair().PublicKey.ToString();
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            Control powRequired = new();
            powRequired.Initialize(ControlType.ERROR, reasonCode: ProtocolReason.POW_REQUIRED);
            SessionChallenge challenge = new();
            challenge.Initialize(X25519.GenerateKeyPair().PublicKey, Filled(0x11), Filled(0x22));

            Task handshake = session.HandshakeAsync(cts.Token).AsTask();

            // The challenge arrives before the handshake has reacted to the proof-of-work demand, so nothing takes it.
            session.RaiseMessagesBackToBack(powRequired, challenge);
            await cts.CancelAsync();

            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handshake);

            Assert.Equal(0L, (long)pools.GetTypeInfo<SessionChallenge>()["Outstanding"]);
        }
        finally
        {
            PacketRegistry.Configure(previous);
        }
    }

    [Fact]
    public async Task HandshakeAsync_WhenProofOfWorkDemandFollowsChallenge_ReturnsDemandToPool()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        IObjectPoolManager? previous = PacketRegistry.Manager;
        using ObjectPoolManager pools = new();
        PacketRegistry.Configure(pools);

        try
        {
            using RaisableFakeSession session = new();
            session.Options.ServerPublicKey = X25519.GenerateKeyPair().PublicKey.ToString();

            SessionChallenge challenge = new();
            challenge.Initialize(X25519.GenerateKeyPair().PublicKey, Filled(0x11), Filled(0x22));
            Control powRequired = new();
            powRequired.Initialize(ControlType.ERROR, reasonCode: ProtocolReason.POW_REQUIRED);

            Task handshake = session.HandshakeAsync(TestContext.Current.CancellationToken).AsTask();
            session.RaiseMessagesBackToBack(challenge, powRequired);

            _ = await Assert.ThrowsAsync<ServerIdentityException>(() => handshake);

            Assert.Equal(0L, (long)pools.GetTypeInfo<Control>()["Outstanding"]);
        }
        finally
        {
            PacketRegistry.Configure(previous);
        }
    }

    [Fact]
    public async Task HandshakeAsync_WhenEstablishedProofIsInvalid_ThrowsServerIdentityExceptionAndTakesTheKeyBack()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        X25519.X25519KeyPair staticKey = X25519.GenerateKeyPair();
        X25519.X25519KeyPair ephemeralKey = X25519.GenerateKeyPair();
        using RaisableFakeSession session = new();
        session.Options.ServerPublicKey = staticKey.PublicKey.ToString();

        // A server that holds the pinned key but ends the handshake with a proof that does not match it.
        session.Sent = packet =>
        {
            if (packet is SessionInit hello)
            {
                Bytes32 serverNonce = Filled(0x11);
                Bytes32 master = HandshakeX25519.ComputeMasterSecret(
                    X25519.Agreement(ephemeralKey.PrivateKey, hello.PublicKey),
                    X25519.Agreement(staticKey.PrivateKey, hello.PublicKey));
                Bytes32 transcript = HandshakeX25519.ComputeTranscriptHash(hello.PublicKey, hello.Nonce, ephemeralKey.PublicKey, serverNonce);
                SessionChallenge challenge = new();
                challenge.Initialize(ephemeralKey.PublicKey, serverNonce, HandshakeX25519.ComputeServerProof(master, transcript));
                session.RaiseMessagesBackToBack(challenge);
            }
            else if (packet is SessionProof clientFinish)
            {
                SessionEstablished established = new();
                established.Initialize(Filled(0x22), sessionToken: 1);
                established.SequenceId = clientFinish.SequenceId;
                session.RaiseMessagesBackToBack(established);
            }
        };

        ServerIdentityException error = await Assert.ThrowsAsync<ServerIdentityException>(
            () => session.HandshakeAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("SessionEstablished", error.Message, StringComparison.Ordinal);
        Assert.Equal(Bytes32.Zero, session.State.Secret);
        Assert.False(session.State.EncryptionEnabled);
    }

    private static Bytes32 Filled(byte value)
    {
        byte[] bytes = new byte[Bytes32.Size];
        Array.Fill(bytes, value);
        return new Bytes32(bytes);
    }
}
