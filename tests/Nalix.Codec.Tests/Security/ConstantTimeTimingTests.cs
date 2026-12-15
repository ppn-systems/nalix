// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Security.Cryptography;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Security.Asymmetric;
using Nalix.Codec.Security.Primitives;
using NalixChaCha20Poly1305 = Nalix.Codec.Security.Aead.ChaCha20Poly1305;

namespace Nalix.Codec.Tests.Security;

[Trait("Category", "Timing")]
public sealed class ConstantTimeTimingTests
{
    private const int SampleCount = 4000;
    private const int FastBatchIterations = 32;
    private const double GrossLeakThreshold = 12.0;

    [Fact]
    public void FixedTimeEquals_EarlyVsLateTagMismatch_ShowsNoGrossTimingLeak()
    {
        byte[] key = new byte[32];
        byte[] nonce = new byte[12];
        byte[] plaintext = new byte[64];
        byte[] aad = new byte[16];
        RandomNumberGenerator.Fill(key);
        RandomNumberGenerator.Fill(nonce);
        RandomNumberGenerator.Fill(plaintext);
        RandomNumberGenerator.Fill(aad);

        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[NalixChaCha20Poly1305.TagSize];
        _ = NalixChaCha20Poly1305.Encrypt(key, nonce, plaintext, aad, ciphertext, tag);

        byte[] earlyMismatchTag = (byte[])tag.Clone();
        earlyMismatchTag[0] ^= 0x01;

        byte[] lateMismatchTag = (byte[])tag.Clone();
        lateMismatchTag[^1] ^= 0x01;

        byte[] scratch = new byte[plaintext.Length];

        double tStat = MeasureWelchT(
            warmupCount: 256,
            sampleCount: SampleCount,
            actionA: () =>
            {
                bool eq = false;
                for (int i = 0; i < FastBatchIterations; i++)
                {
                    eq |= BitwiseOperations.FixedTimeEquals(tag, earlyMismatchTag);
                }

                _ = NalixChaCha20Poly1305.Decrypt(key, nonce, ciphertext, aad, earlyMismatchTag, scratch);
                return eq ? 1 : 0;
            },
            actionB: () =>
            {
                bool eq = false;
                for (int i = 0; i < FastBatchIterations; i++)
                {
                    eq |= BitwiseOperations.FixedTimeEquals(tag, lateMismatchTag);
                }

                _ = NalixChaCha20Poly1305.Decrypt(key, nonce, ciphertext, aad, lateMismatchTag, scratch);
                return eq ? 1 : 0;
            });

        Assert.True(
            Math.Abs(tStat) < GrossLeakThreshold,
            $"Detected potential timing asymmetry in Poly1305/FixedTimeEquals comparison (Welch |t| = {Math.Abs(tStat):F2}, threshold = {GrossLeakThreshold}).");
    }

    [Fact]
    public void Bytes32Equals_EarlyVsLateMismatch_ShowsNoGrossTimingLeak()
    {
        byte[] baseBytes = new byte[32];
        RandomNumberGenerator.Fill(baseBytes);
        Bytes32 expected = new(baseBytes);

        byte[] earlyBytes = (byte[])baseBytes.Clone();
        earlyBytes[0] ^= 0x01;
        Bytes32 earlyMismatch = new(earlyBytes);

        byte[] lateBytes = (byte[])baseBytes.Clone();
        lateBytes[31] ^= 0x01;
        Bytes32 lateMismatch = new(lateBytes);

        double tStat = MeasureWelchT(
            warmupCount: 512,
            sampleCount: SampleCount,
            actionA: () =>
            {
                bool eq = false;
                for (int i = 0; i < FastBatchIterations * 4; i++)
                {
                    eq |= expected.Equals(earlyMismatch);
                }

                return eq ? 1 : 0;
            },
            actionB: () =>
            {
                bool eq = false;
                for (int i = 0; i < FastBatchIterations * 4; i++)
                {
                    eq |= expected.Equals(lateMismatch);
                }

                return eq ? 1 : 0;
            });

        Assert.True(
            Math.Abs(tStat) < GrossLeakThreshold,
            $"Detected potential timing asymmetry in Bytes32.Equals comparison (Welch |t| = {Math.Abs(tStat):F2}, threshold = {GrossLeakThreshold}).");
    }

    [Fact]
    public void X25519Agreement_LowVsHighHammingWeightScalar_ShowsNoGrossTimingLeak()
    {
        byte[] basepointBytes = new byte[32];
        basepointBytes[0] = 9;
        Bytes32 basepoint = new(basepointBytes);

        byte[] lowWeightBytes = new byte[32];
        lowWeightBytes[0] = 8;
        lowWeightBytes[31] = 64;
        Bytes32 lowWeightScalar = new(lowWeightBytes);

        byte[] highWeightBytes = new byte[32];
        Array.Fill(highWeightBytes, (byte)0xFF);
        highWeightBytes[0] &= 248;
        highWeightBytes[31] &= 127;
        highWeightBytes[31] |= 64;
        Bytes32 highWeightScalar = new(highWeightBytes);

        double tStat = MeasureWelchT(
            warmupCount: 64,
            sampleCount: 800,
            actionA: () =>
            {
                Bytes32 s = X25519.Agreement(lowWeightScalar, basepoint);
                return s.IsZero ? 1 : 0;
            },
            actionB: () =>
            {
                Bytes32 s = X25519.Agreement(highWeightScalar, basepoint);
                return s.IsZero ? 1 : 0;
            });

        Assert.True(
            Math.Abs(tStat) < GrossLeakThreshold,
            $"Detected potential timing asymmetry in X25519.Agreement ladder (Welch |t| = {Math.Abs(tStat):F2}, threshold = {GrossLeakThreshold}).");
    }

    private static double MeasureWelchT(
        int warmupCount,
        int sampleCount,
        Func<int> actionA,
        Func<int> actionB)
    {
        int sink = 0;
        for (int i = 0; i < warmupCount; i++)
        {
            sink ^= actionA();
            sink ^= actionB();
        }

        long[] samplesA = new long[sampleCount];
        long[] samplesB = new long[sampleCount];

        int idxA = 0;
        int idxB = 0;
        uint rng = 0x9E3779B9u;

        while (idxA < sampleCount || idxB < sampleCount)
        {
            rng ^= rng << 13;
            rng ^= rng >> 17;
            rng ^= rng << 5;

            bool pickA = idxB >= sampleCount || (idxA < sampleCount && (rng & 1u) == 0u);
            if (pickA)
            {
                long start = Stopwatch.GetTimestamp();
                sink ^= actionA();
                long elapsed = Stopwatch.GetTimestamp() - start;
                samplesA[idxA++] = elapsed;
            }
            else
            {
                long start = Stopwatch.GetTimestamp();
                sink ^= actionB();
                long elapsed = Stopwatch.GetTimestamp() - start;
                samplesB[idxB++] = elapsed;
            }
        }

        if (sink == int.MinValue)
        {
            throw new InvalidOperationException("Unreachable.");
        }

        return ComputeCroppedWelchTStatistic(samplesA, samplesB);
    }

    private static double ComputeCroppedWelchTStatistic(long[] classA, long[] classB)
    {
        Array.Sort(classA);
        Array.Sort(classB);

        // Trim top 10% outliers from each distribution to suppress OS preemption & GC pauses (dudect methodology).
        int countA = (int)(classA.Length * 0.90);
        int countB = (int)(classB.Length * 0.90);

        ComputeMeanAndVariance(classA, countA, out double meanA, out double varA);
        ComputeMeanAndVariance(classB, countB, out double meanB, out double varB);

        double standardError = Math.Sqrt((varA / countA) + (varB / countB));
        if (standardError <= 0.0)
        {
            return 0.0;
        }

        return (meanA - meanB) / standardError;
    }

    private static void ComputeMeanAndVariance(long[] sorted, int count, out double mean, out double variance)
    {
        double sum = 0.0;
        for (int i = 0; i < count; i++)
        {
            sum += sorted[i];
        }

        mean = sum / count;

        double sqDiffSum = 0.0;
        for (int i = 0; i < count; i++)
        {
            double diff = sorted[i] - mean;
            sqDiffSum += diff * diff;
        }

        variance = count > 1 ? sqDiffSum / (count - 1) : 0.0;
    }
}
