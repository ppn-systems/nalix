// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Codec.Security.Symmetric;

/// <summary>
/// Provides encryption and decryption utilities using the Salsa20 stream cipher.
/// Salsa20 is a stream cipher designed by Daniel J. Bernstein that produces a keystream
/// to XOR with plaintext for encryption or with ciphertext for decryption.
/// </summary>
/// <remarks>
/// See <see href="https://cr.yp.to/snuffle/spec.pdf">Salsa20 Specification</see> for details.
/// </remarks>
[System.Runtime.CompilerServices.SkipLocalsInit]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class Salsa20
{
    #region Constants

    /// <summary>
    /// Required nonce length in bytes (64-bit nonce).
    /// </summary>
    public const byte NonceSize = 8;

    #endregion Constants

    #region Encryption/Decryption Methods

    /// <summary>
    /// Encrypts plaintext using the Salsa20 stream cipher, writing the result to a provided buffer.
    /// </summary>
    /// <param name="key">A 16-byte (128-bit) or 32-byte (256-bit) key.</param>
    /// <param name="nonce">An 8-byte (64-bit) nonce.</param>
    /// <param name="counter">Initial 64-bit block counter value, typically 0.</param>
    /// <param name="plaintext">The data to encrypt.</param>
    /// <param name="ciphertext">Buffer to receive the encrypted data; must be at least as large as plaintext.</param>
    /// <returns>Number of bytes written to <paramref name="ciphertext"/>.</returns>
    /// <exception cref="System.ArgumentException">Thrown when the key length, nonce length, or destination buffer size is invalid.</exception>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public static int Encrypt(
        [System.Diagnostics.CodeAnalysis.NotNull] System.ReadOnlySpan<byte> key,
        [System.Diagnostics.CodeAnalysis.NotNull] System.ReadOnlySpan<byte> nonce,
        ulong counter,
        [System.Diagnostics.CodeAnalysis.NotNull] System.ReadOnlySpan<byte> plaintext,
        [System.Diagnostics.CodeAnalysis.NotNull] System.Span<byte> ciphertext)
    {
        ValidateKeyAndNonce(key, nonce);

        if (ciphertext.Length < plaintext.Length)
        {
            throw new System.ArgumentException("Output buffer is too small.", nameof(ciphertext));
        }

        ProcessData(key, nonce, counter, plaintext, ciphertext);
        return plaintext.Length;
    }

    /// <summary>
    /// Decrypts ciphertext using the Salsa20 stream cipher, writing the result to a provided buffer.
    /// </summary>
    /// <param name="key">A 16-byte (128-bit) or 32-byte (256-bit) key.</param>
    /// <param name="nonce">An 8-byte (64-bit) nonce; must match the value used during encryption.</param>
    /// <param name="counter">Initial 64-bit block counter; must match the value used during encryption.</param>
    /// <param name="ciphertext">The data to decrypt.</param>
    /// <param name="plaintext">Buffer to receive the decrypted data.</param>
    /// <returns>Number of bytes written to <paramref name="plaintext"/>.</returns>
    /// <exception cref="System.ArgumentException">Thrown when the key length, nonce length, or destination buffer size is invalid.</exception>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public static int Decrypt(
        [System.Diagnostics.CodeAnalysis.NotNull] System.ReadOnlySpan<byte> key,
        [System.Diagnostics.CodeAnalysis.NotNull] System.ReadOnlySpan<byte> nonce,
        ulong counter,
        [System.Diagnostics.CodeAnalysis.NotNull] System.ReadOnlySpan<byte> ciphertext,
        [System.Diagnostics.CodeAnalysis.NotNull] System.Span<byte> plaintext)
        => Encrypt(key, nonce, counter, ciphertext, plaintext);

    #endregion Encryption/Decryption Methods

    #region Private Helpers

    /// <summary>
    /// Validates that <paramref name="key"/> is 16 or 32 bytes and <paramref name="nonce"/> is 8 bytes.
    /// </summary>
    /// <param name="key"></param>
    /// <param name="nonce"></param>
    /// <exception cref="System.ArgumentException">Thrown when <paramref name="key"/> or <paramref name="nonce"/> has an unsupported length.</exception>
    private static void ValidateKeyAndNonce(
        System.ReadOnlySpan<byte> key,
        System.ReadOnlySpan<byte> nonce)
    {
        if (key.Length is not 16 and not 32)
        {
            throw new System.ArgumentException("Key must be 16 or 32 bytes (128 or 256 bits).", nameof(key));
        }

        if (nonce.Length != NonceSize)
        {
            throw new System.ArgumentException($"Nonce must be {NonceSize} bytes (64 bits). For 24-byte nonces, use XSalsa20.", nameof(nonce));
        }
    }

    /// <summary>
    /// Core Salsa20 processing: generates keystream block by block and XORs with input data.
    /// </summary>
    /// <param name="key"></param>
    /// <param name="nonce"></param>
    /// <param name="counter"></param>
    /// <param name="input"></param>
    /// <param name="output"></param>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void ProcessData(
        System.ReadOnlySpan<byte> key,
        System.ReadOnlySpan<byte> nonce,
        ulong counter,
        System.ReadOnlySpan<byte> input,
        System.Span<byte> output)
    {
        int blockCount = (input.Length + 63) / 64;

        // The 64-bit block counter must not wrap inside one call: the block after 2^64 - 1 would reuse the
        // keystream of block 0 for the same key and nonce.
        if (blockCount > 0 && (ulong)(blockCount - 1) > ulong.MaxValue - counter)
        {
            throw new Nalix.Abstractions.Exceptions.CipherException(
                $"Salsa20 block counter overflow: {blockCount} blocks starting at counter {counter} exceed the 64-bit counter.");
        }

        System.Span<byte> keystream = stackalloc byte[64];

        for (int i = 0; i < blockCount; i++)
        {
            ulong blockCounter = counter + (ulong)i;
            GenerateKeystreamBlock(key, nonce, blockCounter, keystream);

            int offset = i * 64;
            int bytesToProcess = System.Math.Min(64, input.Length - offset);

            for (int j = 0; j < bytesToProcess; j++)
            {
                output[offset + j] = (byte)(input[offset + j] ^ keystream[j]);
            }
        }
    }

    /// <summary>
    /// Generates a single 64-byte Salsa20 keystream block.
    /// </summary>
    /// <param name="key">16 or 32 byte key.</param>
    /// <param name="nonce">8-byte nonce.</param>
    /// <param name="counter">64-bit block counter (low 32 bits = s[8], high 32 bits = s[9]).</param>
    /// <param name="output">64-byte output buffer to receive the keystream block.</param>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void GenerateKeystreamBlock(
        System.ReadOnlySpan<byte> key,
        System.ReadOnlySpan<byte> nonce,
        ulong counter,
        System.Span<byte> output)
    {
        System.Span<uint> s = stackalloc uint[16];

        // Determine constants based on key length (per Salsa20 spec)
        uint c0, c5, c10, c15;
        bool is256BitKey = key.Length == 32;

        if (is256BitKey)
        {
            // "expand 32-byte k"
            c0 = 0x61707865; // "expa"
            c5 = 0x3320646e; // "nd 3"
            c10 = 0x79622d32; // "2-by"
            c15 = 0x6b206574; // "te k"

            // First 16 bytes of key -> s[1..4]
            s[1] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key[..4]);
            s[2] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(4, 4));
            s[3] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(8, 4));
            s[4] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(12, 4));
            // Second 16 bytes of key -> s[11..14]
            s[11] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(16, 4));
            s[12] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(20, 4));
            s[13] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(24, 4));
            s[14] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(28, 4));
        }
        else
        {
            // "expand 16-byte k"
            c0 = 0x61707865; // "expa"
            c5 = 0x3120646e; // "nd 1"
            c10 = 0x79622d36; // "6-by"
            c15 = 0x6b206574; // "te k"

            // Key is repeated in both halves
            s[1] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key[..4]);
            s[2] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(4, 4));
            s[3] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(8, 4));
            s[4] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(12, 4));
            s[11] = s[1];
            s[12] = s[2];
            s[13] = s[3];
            s[14] = s[4];
        }

        // Place constants
        s[0] = c0;
        s[5] = c5;
        s[10] = c10;
        s[15] = c15;

        // Nonce -> s[6..7]
        s[6] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(nonce[..4]);
        s[7] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(4, 4));

        // Counter -> s[8] (low 32 bits), s[9] (high 32 bits)
        s[8] = (uint)(counter & 0xFFFF_FFFFu);
        s[9] = (uint)(counter >> 32);

        // Copy state into working variables
        uint x0 = s[0], x1 = s[1], x2 = s[2], x3 = s[3],
                      x4 = s[4], x5 = s[5], x6 = s[6], x7 = s[7],
                      x8 = s[8], x9 = s[9], x10 = s[10], x11 = s[11],
                      x12 = s[12], x13 = s[13], x14 = s[14], x15 = s[15];

        // 20 rounds = 10 double-rounds (column then row)
        for (int i = 0; i < 10; i++)
        {
            // Column rounds (down each column of the 4x4 matrix)
            QuarterRound(ref x0, ref x4, ref x8, ref x12);
            QuarterRound(ref x5, ref x9, ref x13, ref x1);
            QuarterRound(ref x10, ref x14, ref x2, ref x6);
            QuarterRound(ref x15, ref x3, ref x7, ref x11);
            // Row rounds (across each row)
            QuarterRound(ref x0, ref x1, ref x2, ref x3);
            QuarterRound(ref x5, ref x6, ref x7, ref x4);
            QuarterRound(ref x10, ref x11, ref x8, ref x9);
            QuarterRound(ref x15, ref x12, ref x13, ref x14);
        }

        // Add original state and serialize as little-endian
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output[..4], x0 + s[0]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(4, 4), x1 + s[1]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(8, 4), x2 + s[2]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(12, 4), x3 + s[3]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(16, 4), x4 + s[4]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(20, 4), x5 + s[5]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(24, 4), x6 + s[6]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(28, 4), x7 + s[7]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(32, 4), x8 + s[8]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(36, 4), x9 + s[9]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(40, 4), x10 + s[10]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(44, 4), x11 + s[11]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(48, 4), x12 + s[12]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(52, 4), x13 + s[13]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(56, 4), x14 + s[14]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(60, 4), x15 + s[15]);
    }

    /// <summary>
    /// Salsa20 Quarter Round operation (per Salsa20 specification).
    /// </summary>
    /// <param name="a"></param>
    /// <param name="b"></param>
    /// <param name="c"></param>
    /// <param name="d"></param>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void QuarterRound(
        ref uint a, ref uint b,
        ref uint c, ref uint d)
    {
        b ^= System.Numerics.BitOperations.RotateLeft(a + d, 7);
        c ^= System.Numerics.BitOperations.RotateLeft(b + a, 9);
        d ^= System.Numerics.BitOperations.RotateLeft(c + b, 13);
        a ^= System.Numerics.BitOperations.RotateLeft(d + c, 18);
    }

    #endregion Private Helpers
}
