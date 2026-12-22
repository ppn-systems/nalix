// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security.Hashing;
using Nalix.Environment.Time;
using Nalix.Runtime.Internal.Sessions;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Sessions;

public sealed class SessionResumeProofTests
{
    private const ulong Token = 0x1122334455667788;

    [Fact]
    public void IsRequestValid_WithProofForCurrentWindow_ReturnsTrue()
    {
        SessionSnapshot snapshot = CreateSnapshot();

        Assert.True(SessionResumeProof.IsRequestValid(snapshot, Token, RequestProof(snapshot, Token, 0)));
    }

    [Fact]
    public void IsRequestValid_WithForeignTokenOrExpiredWindow_ReturnsFalse()
    {
        SessionSnapshot snapshot = CreateSnapshot();

        Assert.False(SessionResumeProof.IsRequestValid(snapshot, Token, RequestProof(snapshot, Token + 1, 0)));
        Assert.False(SessionResumeProof.IsRequestValid(snapshot, Token, RequestProof(snapshot, Token, -3)));
    }

    [Fact]
    public void IsRequestValid_WhenSessionHasNoKeyOrCipher_ReturnsFalse()
    {
        SessionSnapshot noCipher = CreateSnapshot();
        noCipher.Algorithm = CipherSuiteType.None;
        SessionSnapshot noKey = CreateSnapshot();
        noKey.Secret = Bytes32.Zero;

        Assert.False(SessionResumeProof.IsRequestValid(noCipher, Token, RequestProof(noCipher, Token, 0)));
        Assert.False(SessionResumeProof.IsRequestValid(noKey, Token, RequestProof(noKey, Token, 0)));
    }

    [Fact]
    public void ComputeResponse_WhenReflectedAsRequest_IsRejected()
    {
        SessionSnapshot snapshot = CreateSnapshot();

        Bytes32 response = SessionResumeProof.ComputeResponse(snapshot, Token);

        Assert.False(SessionResumeProof.IsRequestValid(snapshot, Token, response));
    }

    private static SessionSnapshot CreateSnapshot()
    {
        byte[] secret = new byte[Bytes32.Size];
        Array.Fill(secret, (byte)0x42);
        return new SessionSnapshot { SessionToken = Token, Secret = new Bytes32(secret), Algorithm = CipherSuiteType.Chacha20Poly1305 };
    }

    private static Bytes32 RequestProof(SessionSnapshot snapshot, ulong token, long windowOffset)
    {
        Span<byte> message = stackalloc byte[16];
        Span<byte> proof = stackalloc byte[Bytes32.Size];
        BinaryPrimitives.WriteUInt64LittleEndian(message, token);
        BinaryPrimitives.WriteInt64LittleEndian(message[8..], (Clock.UnixSecondsNow() / 30) + windowOffset);
        HmacKeccak256.Compute(snapshot.Secret.AsSpan(), message, proof);
        return new Bytes32(proof);
    }
}
