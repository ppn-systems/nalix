// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using Nalix.Environment.Datagrams.Paths;
using Xunit;

namespace Nalix.Environment.Tests.Datagrams.Paths;

public sealed class PathValidatorTests
{
    private const int DatagramSize = 64;

    private static readonly SocketAddress s_active = new IPEndPoint(IPAddress.Loopback, 1000).Serialize();
    private static readonly SocketAddress s_candidate = new IPEndPoint(IPAddress.Loopback, 2000).Serialize();

    [Fact]
    public void OnResponse_WhenDataMatchesTheChallenge_AdoptsTheCandidate()
    {
        (PathValidator validator, byte[] challenge) = Challenge();

        bool validated = validator.OnResponse(challenge);

        Assert.True(validated);
        Assert.Equal(s_candidate, validator.Active);
    }

    [Fact]
    public void OnResponse_WhenOneBitDiffers_KeepsTheActiveAddress()
    {
        (PathValidator validator, byte[] challenge) = Challenge();
        challenge[^1] ^= 1;

        bool validated = validator.OnResponse(challenge);

        Assert.False(validated);
        Assert.Equal(s_active, validator.Active);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(PathValidator.ChallengeSize - 1)]
    [InlineData(PathValidator.ChallengeSize + 1)]
    public void OnResponse_WhenLengthDiffers_KeepsTheActiveAddress(int length)
    {
        (PathValidator validator, byte[] challenge) = Challenge();
        byte[] response = new byte[length];
        challenge.AsSpan(0, Math.Min(length, challenge.Length)).CopyTo(response);

        bool validated = validator.OnResponse(response);

        Assert.False(validated);
        Assert.Equal(s_active, validator.Active);
    }

    private static (PathValidator Validator, byte[] Challenge) Challenge()
    {
        PathValidator validator = new();
        validator.OnDatagram(s_active, DatagramSize, largestSoFar: true, now: 0);
        validator.OnDatagram(s_candidate, DatagramSize, largestSoFar: true, now: 0);

        byte[] frame = new byte[1 + PathValidator.ChallengeSize];
        Assert.NotNull(validator.TryWriteChallenge(frame, DatagramSize, now: 0, probeTimeout: 1));
        return (validator, frame[1..]);
    }
}
