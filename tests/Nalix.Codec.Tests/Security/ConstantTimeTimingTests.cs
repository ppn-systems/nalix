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
            inputA: earlyMismatchTag,
            inputB: lateMismatchTag,
            action: candidateTag =>
            {
                bool eq = false;
                for (int i = 0; i < FastBatchIterations; i++)
                {
                    eq |= BitwiseOperations.FixedTimeEquals(tag, candidateTag);
                }

                _ = NalixChaCha20Poly1305.Decrypt(key, nonce, ciphertext, aad, candidateTag, scratch);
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

        byte[] lateBytes = (byte[])baseBytes.Clone();
        lateBytes[31] ^= 0x01;

        double tStat = MeasureWelchT(
            warmupCount: 512,
            sampleCount: SampleCount,
            inputA: earlyBytes,
            inputB: lateBytes,
            action: candidateBytes =>
            {
                Bytes32 candidate = new(candidateBytes);
                bool eq = false;
                for (int i = 0; i < FastBatchIterations * 4; i++)
                {
                    eq |= expected.Equals(candidate);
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

        byte[] highWeightBytes = new byte[32];
        Array.Fill(highWeightBytes, (byte)0xFF);
        highWeightBytes[0] &= 248;
        highWeightBytes[31] &= 127;
        highWeightBytes[31] |= 64;

        double tStat = MeasureWelchT(
            warmupCount: 64,
            sampleCount: 800,
            inputA: lowWeightBytes,
            inputB: highWeightBytes,
            action: scalarBytes =>
            {
                Bytes32 s = X25519.Agreement(new Bytes32(scalarBytes), basepoint);
                return s.IsZero ? 1 : 0;
            });

        Assert.True(
            Math.Abs(tStat) < GrossLeakThreshold,
            $"Detected potential timing asymmetry in X25519.Agreement ladder (Welch |t| = {Math.Abs(tStat):F2}, threshold = {GrossLeakThreshold}).");
    }

    /// <summary>
    /// Positive control: the measurement must still report a comparison that stops at the first mismatch.
    /// </summary>
    [Fact]
    public void EarlyExitComparison_EarlyVsLateMismatch_IsReportedAsLeak()
    {
        byte[] expected = new byte[32];
        RandomNumberGenerator.Fill(expected);

        byte[] earlyBytes = (byte[])expected.Clone();
        earlyBytes[0] ^= 0x01;

        byte[] lateBytes = (byte[])expected.Clone();
        lateBytes[31] ^= 0x01;

        double tStat = MeasureWelchT(
            warmupCount: 512,
            sampleCount: SampleCount,
            inputA: earlyBytes,
            inputB: lateBytes,
            action: candidateBytes =>
            {
                int matched = 0;
                for (int i = 0; i < FastBatchIterations * 4; i++)
                {
                    int index = 0;
                    while (index < expected.Length && expected[index] == candidateBytes[index])
                    {
                        index++;
                    }

                    matched += index;
                }

                return matched;
            });

        Assert.True(
            Math.Abs(tStat) >= GrossLeakThreshold,
            $"The measurement missed a deliberate timing leak (Welch |t| = {Math.Abs(tStat):F2}, threshold = {GrossLeakThreshold}).");
    }

    /// <summary>
    /// Compares the time <paramref name="action"/> takes for two inputs of equal length.
    /// </summary>
    /// <remarks>
    /// Both inputs go through one delegate and one buffer, filled before the clock starts. With a delegate or an
    /// address of its own, each input would also be measured with its own compiled code and memory alignment, which
    /// can exceed the threshold even for two identical inputs.
    /// </remarks>
    private static double MeasureWelchT(
        int warmupCount,
        int sampleCount,
        byte[] inputA,
        byte[] inputB,
        Func<byte[], int> action)
    {
        byte[] input = new byte[inputA.Length];

        int sink = 0;
        for (int i = 0; i < warmupCount; i++)
        {
            inputA.CopyTo(input, 0);
            sink ^= action(input);
            inputB.CopyTo(input, 0);
            sink ^= action(input);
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
            (pickA ? inputA : inputB).CopyTo(input, 0);

            long start = Stopwatch.GetTimestamp();
            sink ^= action(input);
            long elapsed = Stopwatch.GetTimestamp() - start;

            if (pickA)
            {
                samplesA[idxA++] = elapsed;
            }
            else
            {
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
