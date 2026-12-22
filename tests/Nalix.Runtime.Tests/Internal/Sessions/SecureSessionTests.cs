// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Runtime.Internal.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Sessions;

public sealed class SecureSessionTests
{
    [Fact]
    public void InstallKey_WhenFramesWereExchangedBefore_SetsKeyAndRestartsSequences()
    {
        using FakeConnection connection = CreateConnectionWithProgress();
        Bytes32 key = CreateKey(0x21);

        new SecureSession(connection).InstallKey(key);

        Assert.Equal(key, connection.Secret);
        Assert.Equal(CipherSuiteType.Chacha20Poly1305, connection.Algorithm);
        Assert.Equal(0u, connection.Transport.SendSequence.Current());
        Assert.Equal(0u, connection.Transport.ReceiveSequence.Current());
        Assert.False(new SecureSession(connection).IsEstablished);
    }

    [Theory]
    [InlineData(PermissionLevel.NONE, PermissionLevel.ESTABLISHED)]
    [InlineData(PermissionLevel.USER, PermissionLevel.USER)]
    public void CompleteHandshake_WithInitialLevel_EstablishesWithoutLoweringLevel(PermissionLevel initial, PermissionLevel expected)
    {
        using FakeConnection connection = new() { Level = initial };

        new SecureSession(connection).CompleteHandshake();

        Assert.True(new SecureSession(connection).IsEstablished);
        Assert.Equal(expected, connection.Level);
    }

    [Theory]
    [InlineData(PermissionLevel.NONE, PermissionLevel.POW_VERIFIED)]
    [InlineData(PermissionLevel.USER, PermissionLevel.USER)]
    public void GrantProofOfWork_WithInitialLevel_NeverLowersLevel(PermissionLevel initial, PermissionLevel expected)
    {
        using FakeConnection connection = new() { Level = initial };

        new SecureSession(connection).GrantProofOfWork();

        Assert.Equal(expected, connection.Level);
        Assert.False(new SecureSession(connection).IsEstablished);
    }

    [Fact]
    public void Rekey_WhenEstablished_RatchetsKeyAndRestartsSequencesKeepingCipher()
    {
        using FakeConnection connection = CreateConnectionWithProgress();
        Bytes32 previous = connection.Secret;

        new SecureSession(connection).Rekey();

        Assert.Equal(HandshakeX25519.DeriveRekeySecret(previous), connection.Secret);
        Assert.Equal(CipherSuiteType.Salsa20Poly1305, connection.Algorithm);
        Assert.Equal(0u, connection.Transport.SendSequence.Current());
        Assert.Equal(0u, connection.Transport.ReceiveSequence.Current());
    }

    [Fact]
    public void ChangeCipher_WhenEstablished_KeepsKeyAndSequences()
    {
        using FakeConnection connection = CreateConnectionWithProgress();
        Bytes32 key = connection.Secret;

        new SecureSession(connection).ChangeCipher(CipherSuiteType.Chacha20Poly1305);

        Assert.Equal(CipherSuiteType.Chacha20Poly1305, connection.Algorithm);
        Assert.Equal(key, connection.Secret);
        Assert.Equal(1u, connection.Transport.SendSequence.Current());
        Assert.Equal(1u, connection.Transport.ReceiveSequence.Current());
    }

    [Fact]
    public void IsNegotiableCipher_WithEverySuite_AcceptsOnlyAuthenticatedSuites()
    {
        foreach (CipherSuiteType suite in Enum.GetValues<CipherSuiteType>())
        {
            bool authenticated = suite is CipherSuiteType.Chacha20Poly1305 or CipherSuiteType.Salsa20Poly1305;
            Assert.Equal(authenticated, SecureSession.IsNegotiableCipher(suite));
        }
    }

    private static FakeConnection CreateConnectionWithProgress()
    {
        FakeConnection connection = new() { Secret = CreateKey(0x11), Algorithm = CipherSuiteType.Salsa20Poly1305 };
        _ = connection.Transport.SendSequence.Next();
        _ = connection.Transport.ReceiveSequence.Next();
        return connection;
    }

    private static Bytes32 CreateKey(byte value)
    {
        byte[] bytes = new byte[Bytes32.Size];
        Array.Fill(bytes, value);
        return new Bytes32(bytes);
    }
}
