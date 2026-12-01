// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Threading;

namespace Nalix.Environment.Time;

/// <summary>
/// Provides time synchronization and timestamp helpers.
/// The clock keeps a local estimate of UTC that can be nudged toward an
/// external reference without replacing the system clock.
/// </summary>
[StackTraceHidden]
[DebuggerStepThrough]
public static partial class Clock
{
    #region Constants and Fields

    // Baseline values used to anchor the monotonic stopwatch to UTC time.
    private static readonly DateTime s_utcBase;
    private static readonly long s_utcBaseTicks;
    private static readonly Stopwatch s_utcStopwatch;
    private static readonly double s_swToDateTimeTicks;
    private static long s_offsetTicks;

    #endregion Constants and Fields

    #region Properties

    /// <summary>
    /// Gets the frequency of the high-resolution timer in ticks per second.
    /// </summary>
    public static long TicksPerSecond => Stopwatch.Frequency;

    /// <summary>
    /// Gets the current synchronization offset applied to <see cref="NowUtc"/>.
    /// </summary>
    public static TimeSpan SynchronizationOffset => TimeSpan.FromTicks(Interlocked.Read(ref s_offsetTicks));

    /// <summary>
    /// Gets the current synchronization offset in milliseconds applied to <see cref="NowUtc"/>.
    /// </summary>
    public static double SynchronizationOffsetMilliseconds
        => (double)Interlocked.Read(ref s_offsetTicks) / TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// Gets a <see cref="System.TimeProvider"/> backed by <see cref="NowUtc"/> and <see cref="MonoTicksNow"/>.
    /// </summary>
    public static TimeProvider TimeProvider => ClockTimeProvider.Instance;

    #endregion Properties

    #region Constructors

    static Clock()
    {
        // The initial estimate is based on the current UTC time and then refined
        // by later synchronization calls.
        s_utcStopwatch = Stopwatch.StartNew();
        s_utcBase = DateTime.UtcNow;
        s_utcBaseTicks = s_utcBase.Ticks;
        s_swToDateTimeTicks = (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
    }

    #endregion Constructors

    #region Synchronization

    /// <summary>
    /// Synchronizes the clock baseline against an authoritative UTC timestamp.
    /// </summary>
    /// <param name="authoritativeUtc">The authoritative UTC timestamp.</param>
    public static void Synchronize(DateTime authoritativeUtc)
    {
        DateTime utc = authoritativeUtc.Kind == DateTimeKind.Utc
            ? authoritativeUtc
            : authoritativeUtc.ToUniversalTime();

        long rawTicks = GetUnsynchronizedUtcTicks();
        _ = Interlocked.Exchange(ref s_offsetTicks, utc.Ticks - rawTicks);
    }

    /// <summary>
    /// Sets the explicit synchronization offset applied to <see cref="NowUtc"/>.
    /// </summary>
    /// <param name="offset">The offset to apply relative to the local baseline.</param>
    public static void ApplyOffset(TimeSpan offset)
        => _ = Interlocked.Exchange(ref s_offsetTicks, offset.Ticks);

    /// <summary>
    /// Adjusts the current synchronization offset incrementally by <paramref name="delta"/>.
    /// </summary>
    /// <param name="delta">The incremental adjustment to apply.</param>
    public static void NudgeOffset(TimeSpan delta)
        => _ = Interlocked.Add(ref s_offsetTicks, delta.Ticks);

    /// <summary>
    /// Clears any applied synchronization offset and restores the local baseline.
    /// </summary>
    public static void ResetSynchronization()
        => _ = Interlocked.Exchange(ref s_offsetTicks, 0L);

    private static long GetUnsynchronizedUtcTicks()
        => s_utcBaseTicks + (long)(s_utcStopwatch.ElapsedTicks * s_swToDateTimeTicks);

    #endregion Synchronization

    #region Nested Types

    private sealed class ClockTimeProvider : TimeProvider
    {
        public static readonly ClockTimeProvider Instance = new();

        public override long TimestampFrequency => Stopwatch.Frequency;

        public override DateTimeOffset GetUtcNow() => new(NowUtc());

        public override long GetTimestamp() => MonoTicksNow();
    }

    #endregion Nested Types
}
