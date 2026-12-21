// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Environment.Time;

namespace Nalix.Traversal.Internal;

/// <summary>
/// A high-performance, byte-level Token Bucket rate limiter.
/// Designed for limiting bandwidth of P2P Reflector sessions.
/// </summary>
internal sealed class TokenBucket
{
    private readonly long _capacity;
    private readonly long _fillRate;
    private readonly Lock _lock = new();

    private long _tokens;
    private long _lastRefillTicks;

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenBucket"/> class.
    /// </summary>
    /// <param name="capacity">The maximum burst capacity (in bytes).</param>
    /// <param name="fillRate">The refill rate (in bytes per second).</param>
    public TokenBucket(long capacity, long fillRate)
    {
        _capacity = capacity;
        _fillRate = fillRate;
        _tokens = capacity; // Start full
        _lastRefillTicks = Clock.MonoTicksNow();
    }

    /// <summary>
    /// Attempts to consume the specified number of tokens (bytes).
    /// </summary>
    /// <param name="amount">The number of tokens to consume.</param>
    /// <returns><c>true</c> if the tokens were successfully consumed; otherwise, <c>false</c>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryConsume(int amount)
    {
        if (amount > _capacity)
        {
            return false;
        }

        lock (_lock)
        {
            long now = Clock.MonoTicksNow();
            long deltaTicks = now - _lastRefillTicks;

            if (deltaTicks > 0)
            {
                // Widen to 128 bits: deltaTicks * _fillRate overflows a long after a long idle
                // period (about 15 minutes at 10 MiB/s with a 1 GHz Stopwatch), which would leave
                // the bucket empty for good. Clamp to capacity before narrowing back.
                Int128 generatedWide = (Int128)deltaTicks * _fillRate / Stopwatch.Frequency;
                long generated = generatedWide >= _capacity ? _capacity : (long)generatedWide;

                if (generated > 0)
                {
                    // Compared against the room left rather than added first: with a capacity above long.MaxValue / 2
                    // the sum would overflow to a negative balance and reject every send until the next refill.
                    if (generated >= _capacity - _tokens)
                    {
                        // A full bucket banks nothing more, so the leftover time is dropped.
                        _tokens = _capacity;
                        _lastRefillTicks = now;
                    }
                    else
                    {
                        _tokens += generated;

                        // Advance only by the time the whole tokens took (rounded up), so the part token earned
                        // since then carries over to the next refill instead of being thrown away.
                        _lastRefillTicks += (long)(((Int128)generated * Stopwatch.Frequency + _fillRate - 1) / _fillRate);
                    }
                }
            }

            if (_tokens >= amount)
            {
                _tokens -= amount;
                return true;
            }

            return false;
        }
    }
}
