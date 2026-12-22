// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Security.Asymmetric;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Internal;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Internal;

public sealed class ClientHandshakeTests
{
    [Fact]
    public void Dispose_AfterSecretsWereDerived_WipesKeyPairAndEverySecret()
    {
        using RaisableFakeSession session = new();
        ClientHandshake handshake = new(session, CancellationToken.None);
        string[] secrets = ["_sharedSecretEE", "_sharedSecretSE", "_masterSecret", "_sessionKey"];
        Bytes32 filled = X25519.GenerateKeyPair().PublicKey;
        foreach (string name in secrets)
        {
            Field(name).SetValue(handshake, filled);
        }

        Assert.False(KeyPair(handshake).PrivateKey.IsZero);

        handshake.Dispose();

        Assert.True(KeyPair(handshake).PrivateKey.IsZero);
        foreach (string name in secrets)
        {
            Assert.True(((Bytes32)Field(name).GetValue(handshake)!).IsZero, name);
        }
    }

    private static X25519.X25519KeyPair KeyPair(ClientHandshake handshake)
        => (X25519.X25519KeyPair)Field("_clientKey").GetValue(handshake)!;

    private static FieldInfo Field(string name)
        => typeof(ClientHandshake).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
}
