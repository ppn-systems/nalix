// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Identity.Contracts;

namespace Nalix.Identity.Tests.Contracts;

public sealed class IdentityAccessTests
{
    [Fact]
    public void Deserialize_WhenTokenRequestSerialized_PreservesFieldsAndOpCode()
    {
        IdentityAccess source = new();
        source.InitializeTokenRequest(IdentityProvider.GOOGLE, "eyJ.eyJ.sig");

        IdentityAccess result = IdentityAccess.Deserialize(source.Serialize());

        Assert.Equal((ushort)ProtocolOpCode.IDENTITY_ACCESS, result.Header.OpCode);
        Assert.Equal(IdentityAccessStage.TOKEN_REQUEST, result.Stage);
        Assert.Equal(IdentityProvider.GOOGLE, result.Provider);
        Assert.Equal(PermissionLevel.NONE, result.AccessLevel);
        Assert.Equal("eyJ.eyJ.sig", result.TokenOrCode);
        Assert.Equal(string.Empty, result.UriOrEmail);
    }

    [Fact]
    public void Deserialize_WhenDeviceChallengeSerialized_PreservesChallengeFields()
    {
        IdentityAccess source = new();
        source.InitializeDeviceChallenge(
            IdentityProvider.GITHUB,
            "WDJB-MJHT",
            "https://github.com/login/device",
            intervalSeconds: 5,
            expiresInSeconds: 300);

        IdentityAccess result = IdentityAccess.Deserialize(source.Serialize());

        Assert.Equal(IdentityAccessStage.DEVICE_CHALLENGE, result.Stage);
        Assert.Equal(IdentityProvider.GITHUB, result.Provider);
        Assert.Equal("WDJB-MJHT", result.TokenOrCode);
        Assert.Equal("https://github.com/login/device", result.UriOrEmail);
        Assert.Equal((ushort)5, result.IntervalSeconds);
        Assert.Equal((ushort)300, result.ExpiresInSeconds);
    }

    [Fact]
    public void Validate_WhenTokenExceedsMaxLength_ReturnsFalse()
    {
        using IdentityAccess packet = PacketBase<IdentityAccess>.Create();
        packet.InitializeTokenRequest(
            IdentityProvider.MICROSOFT,
            new string('a', IdentityAccess.MaxTokenLength + 1));

        bool valid = packet.Validate(out string? reason);

        Assert.False(valid);
        Assert.NotNull(reason);
    }

    [Fact]
    public void Validate_WhenDeviceStartUsesNonGitHubProvider_ReturnsFalse()
    {
        using IdentityAccess packet = PacketBase<IdentityAccess>.Create();
        packet.InitializeDeviceStart(IdentityProvider.GOOGLE);

        bool valid = packet.Validate(out string? reason);

        Assert.False(valid);
        Assert.NotNull(reason);
    }

    [Fact]
    public void Validate_WhenClientRequestSetsAccessLevel_ReturnsFalse()
    {
        using IdentityAccess tokenReq = PacketBase<IdentityAccess>.Create();
        tokenReq.InitializeTokenRequest(IdentityProvider.GOOGLE, "eyJ.eyJ.sig");
        tokenReq.AccessLevel = PermissionLevel.OWNER;
        Assert.False(tokenReq.Validate(out _));

        using IdentityAccess deviceReq = PacketBase<IdentityAccess>.Create();
        deviceReq.InitializeDeviceStart(IdentityProvider.GITHUB);
        deviceReq.AccessLevel = PermissionLevel.OBSERVER;
        Assert.False(deviceReq.Validate(out _));
    }

    [Fact]
    public void ResetForPool_WhenCalledAfterResponse_ClearsAllFields()
    {
        using IdentityAccess packet = PacketBase<IdentityAccess>.Create();
        packet.InitializeResponse(IdentityProvider.GOOGLE, ProtocolReason.NONE, PermissionLevel.OBSERVER, "admin@example.com");

        packet.ResetForPool();

        Assert.Equal(IdentityAccessStage.NONE, packet.Stage);
        Assert.Equal(IdentityProvider.NONE, packet.Provider);
        Assert.Equal(ProtocolReason.NONE, packet.Reason);
        Assert.Equal(PermissionLevel.NONE, packet.AccessLevel);
        Assert.Equal((ushort)0, packet.IntervalSeconds);
        Assert.Equal((ushort)0, packet.ExpiresInSeconds);
        Assert.Equal(string.Empty, packet.TokenOrCode);
        Assert.Equal(string.Empty, packet.UriOrEmail);
    }

    [Theory]
    [InlineData(IdentityProvider.APPLE)]
    [InlineData(IdentityProvider.CUSTOM_OIDC)]
    public void Validate_WhenTokenRequestUsesAppleOrCustomOidc_ReturnsTrue(IdentityProvider provider)
    {
        using IdentityAccess packet = PacketBase<IdentityAccess>.Create();
        packet.InitializeTokenRequest(provider, "eyJ.eyJ.sig");

        bool valid = packet.Validate(out string? reason);

        Assert.True(valid);
        Assert.Null(reason);
    }
}
