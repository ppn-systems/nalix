// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security.Hashing;
using Nalix.Environment.Time;

namespace Nalix.Runtime.Internal.Sessions;

/// <summary>
/// Computes and checks the proofs of possession exchanged when a session is resumed.
/// </summary>
internal static class SessionResumeProof
{
    /// <summary>The length in seconds of the time window a proof is bound to.</summary>
    private const int WindowSeconds = 30;

    /// <summary>
    /// Domain-separation label prefixed to the message of the session resume RESPONSE proof.
    /// Must match <c>ResumeResponseProofLabel</c> in <c>Nalix.SDK.Transport.Extensions.ResumeExtensions</c>.
    /// </summary>
    private static ReadOnlySpan<byte> ResumeResponseProofLabel => "nalix.resume.response"u8;

    /// <summary>
    /// Checks the client's proof that it holds the key of the stored session.
    /// </summary>
    /// <param name="snapshot">The stored session the client asks to resume.</param>
    /// <param name="sessionToken">The session token the client sent.</param>
    /// <param name="proof">The proof the client sent.</param>
    /// <returns><see langword="true"/> when the session can be resumed and the proof matches.</returns>
    internal static bool IsRequestValid(SessionSnapshot snapshot, ulong sessionToken, Bytes32 proof)
    {
        // The response is encrypted under the restored session, which needs a negotiated cipher suite.
        if (snapshot.Secret.IsZero || snapshot.Algorithm == CipherSuiteType.None)
        {
            return false;
        }

        Span<byte> messageBytes = stackalloc byte[16];
        Span<byte> expectedProofBytes = stackalloc byte[32];

        BinaryPrimitives.WriteUInt64LittleEndian(messageBytes, sessionToken);

        long currentWindow = Clock.UnixSecondsNow() / WindowSeconds;

        // SEC-16: Validate proof-of-possession (MAC) using the stored session secret and sliding window.
        // We compute HMAC-Keccak256(Secret, SessionToken || TimeWindow) for t-1, t, t+1.
        for (long w = currentWindow - 1; w <= currentWindow + 1; w++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(messageBytes[8..], w);
            HmacKeccak256.Compute(snapshot.Secret.AsSpan(), messageBytes, expectedProofBytes);

            if (proof == new Bytes32(expectedProofBytes))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the server's proof over the token that replaces the one the client just used.
    /// </summary>
    /// <param name="snapshot">The stored session that was resumed.</param>
    /// <param name="newToken">The new session token.</param>
    /// <returns>The proof to send in the resume response.</returns>
    internal static Bytes32 ComputeResponse(SessionSnapshot snapshot, ulong newToken)
    {
        // The response proof is HMAC-Keccak256(Secret, label || NewToken || TimeWindow). The label keeps it apart from
        // a request proof, so a client's own request proof cannot be reflected back to it as a resume response.
        ReadOnlySpan<byte> label = ResumeResponseProofLabel;
        Span<byte> messageBytes = stackalloc byte[ResumeResponseProofLabel.Length + 16];
        label.CopyTo(messageBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(messageBytes[label.Length..], newToken);
        BinaryPrimitives.WriteInt64LittleEndian(messageBytes[(label.Length + 8)..], Clock.UnixSecondsNow() / WindowSeconds);
        Span<byte> proofBytes = stackalloc byte[32];
        HmacKeccak256.Compute(snapshot.Secret.AsSpan(), messageBytes, proofBytes);

        return new Bytes32(proofBytes);
    }
}
