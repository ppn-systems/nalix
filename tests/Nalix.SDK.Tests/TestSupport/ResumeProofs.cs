// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Security.Hashing;

namespace Nalix.SDK.Tests.TestSupport;

/// <summary>
/// Computes session resume proofs the way the server does, for fakes that answer a resume request.
/// </summary>
internal static class ResumeProofs
{
    /// <summary>
    /// The label the server prefixes to the response proof message (see <c>SessionHandlers</c>).
    /// </summary>
    public static ReadOnlySpan<byte> ResponseLabel => "nalix.resume.response"u8;

    /// <summary>
    /// The request proof: HMAC-Keccak256(secret, token || window).
    /// </summary>
    public static Bytes32 Request(Bytes32 secret, ulong token, long window)
    {
        Span<byte> message = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(message, token);
        BinaryPrimitives.WriteInt64LittleEndian(message[8..], window);

        Span<byte> proof = stackalloc byte[Bytes32.Size];
        HmacKeccak256.Compute(secret.AsSpan(), message, proof);
        return new Bytes32(proof);
    }

    /// <summary>
    /// The response proof: HMAC-Keccak256(secret, label || token || window).
    /// </summary>
    public static Bytes32 Response(Bytes32 secret, ulong token, long window)
    {
        ReadOnlySpan<byte> label = ResponseLabel;
        Span<byte> message = stackalloc byte[ResponseLabel.Length + 16];
        label.CopyTo(message);
        BinaryPrimitives.WriteUInt64LittleEndian(message[label.Length..], token);
        BinaryPrimitives.WriteInt64LittleEndian(message[(label.Length + 8)..], window);

        Span<byte> proof = stackalloc byte[Bytes32.Size];
        HmacKeccak256.Compute(secret.AsSpan(), message, proof);
        return new Bytes32(proof);
    }
}
