// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Storage;

/// <summary>
/// Deterministic controllable clock for simulation testing.
/// </summary>
public sealed class DeterministicClock : IDatabaseClock
{
    private long _utcNowUnixMilliseconds;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeterministicClock"/> class.
    /// </summary>
    /// <param name="initialUnixMilliseconds">The initial Unix timestamp in milliseconds.</param>
    public DeterministicClock(long initialUnixMilliseconds = 1700000000000L)
        => _utcNowUnixMilliseconds = initialUnixMilliseconds;

    /// <inheritdoc/>
    public long UtcNowUnixMilliseconds => Volatile.Read(ref _utcNowUnixMilliseconds);

    /// <summary>
    /// Advances the clock by <paramref name="deltaMilliseconds"/>.
    /// </summary>
    /// <param name="deltaMilliseconds">The positive or zero delta in milliseconds.</param>
    public void AdvanceMilliseconds(long deltaMilliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaMilliseconds);
        _ = Interlocked.Add(ref _utcNowUnixMilliseconds, deltaMilliseconds);
    }

    /// <summary>
    /// Sets the clock explicitly to <paramref name="unixMilliseconds"/>.
    /// </summary>
    /// <param name="unixMilliseconds">The new Unix timestamp in milliseconds.</param>
    public void SetUtcNowUnixMilliseconds(long unixMilliseconds)
        => Volatile.Write(ref _utcNowUnixMilliseconds, unixMilliseconds);
}
