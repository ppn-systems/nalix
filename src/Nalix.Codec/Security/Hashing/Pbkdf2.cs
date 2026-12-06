// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Codec.Options;
using Nalix.Codec.Security.Internal;
using Nalix.Codec.Security.Primitives;
using Nalix.Environment.Configuration;
using Nalix.Environment.Random;

namespace Nalix.Codec.Security.Hashing;

/// <summary>
/// Provides secure credential hashing and verification using PBKDF2_I.
/// </summary>
public static class Pbkdf2
{
    #region Constants

    /// <summary>
    /// Legacy encoded format version without embedded iteration count.
    /// </summary>
    private const byte LegacyVersion = 2;

    /// <summary>
    /// Unified version for encoded format (embeds iteration count).
    /// </summary>
    private const byte Version = 3;

    /// <summary>
    /// Standard key size in bytes.
    /// </summary>
    public const int KeySize = 32;

    /// <summary>
    /// Standard salt size in bytes.
    /// </summary>
    public const int SaltSize = 32;

    /// <summary>
    /// Base iteration count for PBKDF2_I.
    /// Loaded from SecurityOptions if available, otherwise defaults to 310,000.
    /// </summary>
    public static int Iterations => ConfigurationManager.Instance.Get<SecurityOptions>().Pbkdf2Iterations;

    #endregion Constants

    #region Public Methods

    /// <summary>
    /// Generates a hash for a credential using PBKDF2_I and returns the salt and hash.
    /// </summary>
    /// <param name="credential">The plaintext credential to hash.</param>
    /// <param name="salt">The generated salt.</param>
    /// <param name="hash">The derived hash.</param>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public static void Hash(
        [System.Diagnostics.CodeAnalysis.NotNull] string credential,
        [System.Diagnostics.CodeAnalysis.NotNull] out byte[] salt,
        [System.Diagnostics.CodeAnalysis.NotNull] out byte[] hash)
    {
        salt = Csprng.GetBytes(SaltSize);
        using PBKDF2 pbkdf2 = new(salt, Iterations, KeySize);
        hash = pbkdf2.GenerateKey(credential);
    }

    /// <summary>
    /// Verifies whether the provided credential matches the stored hash.
    /// </summary>
    /// <param name="credential">The credential to verify.</param>
    /// <param name="salt">The salt used for hashing.</param>
    /// <param name="hash">The stored hash to compare against.</param>
    /// <returns><c>true</c> if the credential is valid; otherwise, <c>false</c>.</returns>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    [return: System.Diagnostics.CodeAnalysis.NotNull]
    public static bool Verify(
        [System.Diagnostics.CodeAnalysis.NotNull] string credential,
        [System.Diagnostics.CodeAnalysis.NotNull] byte[] salt,
        [System.Diagnostics.CodeAnalysis.NotNull] byte[] hash)
    {
        using PBKDF2 pbkdf2 = new(salt, Iterations, KeySize);
        return BitwiseOperations.FixedTimeEquals(pbkdf2.GenerateKey(credential), hash);
    }

    /// <summary>
    /// Encodes a hashed credential with versioning, salt, and hash into a Base64 string.
    /// </summary>
    public static class Encoded
    {
        /// <summary>
        /// Generates a Base64Value-encoded string containing version, iterations, salt, and hash for a credential.
        /// Format: [version (1 byte)] + [iterations (4 bytes LE)] + [salt (32 bytes)] + [hash (32 bytes)].
        /// </summary>
        /// <param name="credential">The plaintext credential.</param>
        /// <returns>A Base64Value-encoded string containing version, iterations, salt, and hash.</returns>
        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        [return: System.Diagnostics.CodeAnalysis.NotNull]
        public static string Hash(
            [System.Diagnostics.CodeAnalysis.NotNull] string credential)
        {
            int iterations = Iterations;
            byte[] salt = Csprng.GetBytes(SaltSize);
            using PBKDF2 pbkdf2 = new(salt, iterations, KeySize);
            byte[] hash = pbkdf2.GenerateKey(credential);

            byte[] blob = new byte[1 + sizeof(int) + salt.Length + hash.Length];
            blob[0] = Version;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(1, sizeof(int)), iterations);
            Array.Copy(salt, 0, blob, 1 + sizeof(int), salt.Length);
            Array.Copy(hash, 0, blob, 1 + sizeof(int) + salt.Length, hash.Length);
            return Convert.ToBase64String(blob);
        }

        /// <summary>
        /// Verifies a credential against a Base64Value-encoded hash with version information.
        /// Supports v3 (embedded iterations) and v2 (configured iterations fallback).
        /// </summary>
        /// <param name="credential">The credential to verify.</param>
        /// <param name="encoded"></param>
        /// <returns><c>true</c> if the credential matches; otherwise, <c>false</c>.</returns>
        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        [return: System.Diagnostics.CodeAnalysis.NotNull]
        public static bool Verify(
            [System.Diagnostics.CodeAnalysis.NotNull] string credential,
            [System.Diagnostics.CodeAnalysis.NotNull] string encoded)
        {
            if (!TryParse(encoded, out byte[] salt, out byte[] hash, out byte version, out int iterations))
            {
                return false;
            }

            if (version == Version)
            {
                using PBKDF2 pbkdf2 = new(salt, iterations, KeySize);
                return BitwiseOperations.FixedTimeEquals(pbkdf2.GenerateKey(credential), hash);
            }

            return version == LegacyVersion && Pbkdf2.Verify(credential, salt, hash);
        }

        /// <summary>
        /// Parses an encoded Base64([ver|salt|hash]) or ([ver|iterations|salt|hash]) into parts without throwing.
        /// </summary>
        /// <param name="encoded"></param>
        /// <param name="salt"></param>
        /// <param name="hash"></param>
        /// <param name="version"></param>
        internal static bool TryParse(string encoded,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[] salt,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[] hash,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte version)
            => TryParse(encoded, out salt, out hash, out version, out _);

        internal static bool TryParse(string encoded,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[] salt,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[] hash,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte version,
            out int iterations)
        {
            salt = [];
            hash = [];
            version = 0;
            iterations = 0;

            if (string.IsNullOrEmpty(encoded))
            {
                return false;
            }

            try
            {
                byte[] blob = Convert.FromBase64String(encoded);
                if (blob.Length == 0)
                {
                    return false;
                }

                version = blob[0];

                const int legacyLength = 1 + SaltSize + KeySize;
                const int v3Length = 1 + sizeof(int) + SaltSize + KeySize;

                if (version == LegacyVersion && blob.Length == legacyLength)
                {
                    iterations = Iterations;
                    salt = new byte[SaltSize];
                    hash = new byte[KeySize];
                    Buffer.BlockCopy(blob, 1, salt, 0, SaltSize);
                    Buffer.BlockCopy(blob, 1 + SaltSize, hash, 0, KeySize);
                    return true;
                }

                if (version == Version && blob.Length == v3Length)
                {
                    int parsedIterations = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(1, sizeof(int)));
                    if (parsedIterations < 1)
                    {
                        return false;
                    }

                    iterations = parsedIterations;
                    salt = new byte[SaltSize];
                    hash = new byte[KeySize];
                    Buffer.BlockCopy(blob, 1 + sizeof(int), salt, 0, SaltSize);
                    Buffer.BlockCopy(blob, 1 + sizeof(int) + SaltSize, hash, 0, KeySize);
                    return true;
                }

                return false;
            }
            catch (System.FormatException)
            {
                return false;
            }
        }
    }

    #endregion Public Methods
}
