// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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
    public static TimeSpan SynchronizationOffset => TimeSpan.FromTicks(Volatile.Read(ref s_offsetTicks));

    /// <summary>
    /// Gets the current synchronization offset in milliseconds applied to <see cref="NowUtc"/>.
    /// </summary>
    public static double SynchronizationOffsetMilliseconds
        => (double)Volatile.Read(ref s_offsetTicks) / TimeSpan.TicksPerMillisecond;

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
        long newOffset = utc.Ticks - rawTicks;
        ValidateOffsetInRange(rawTicks, newOffset, nameof(authoritativeUtc));
        _ = Interlocked.Exchange(ref s_offsetTicks, newOffset);
    }

    /// <summary>
    /// Sets the explicit synchronization offset applied to <see cref="NowUtc"/>.
    /// </summary>
    /// <param name="offset">The offset to apply relative to the local baseline.</param>
    public static void ApplyOffset(TimeSpan offset)
    {
        long rawTicks = GetUnsynchronizedUtcTicks();
        ValidateOffsetInRange(rawTicks, offset.Ticks, nameof(offset));
        _ = Interlocked.Exchange(ref s_offsetTicks, offset.Ticks);
    }

    /// <summary>
    /// Adjusts the current synchronization offset incrementally by <paramref name="delta"/>.
    /// </summary>
    /// <param name="delta">The incremental adjustment to apply.</param>
    public static void NudgeOffset(TimeSpan delta)
    {
        long rawTicks = GetUnsynchronizedUtcTicks();
        while (true)
        {
            long current = Volatile.Read(ref s_offsetTicks);
            long updated;
            try
            {
                updated = checked(current + delta.Ticks);
            }
            catch (OverflowException)
            {
                throw new ArgumentOutOfRangeException(nameof(delta), delta, "Adjusted clock offset overflows Int64 ticks.");
            }

            ValidateOffsetInRange(rawTicks, updated, nameof(delta));
            if (Interlocked.CompareExchange(ref s_offsetTicks, updated, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Clears any applied synchronization offset and restores the local baseline.
    /// </summary>
    public static void ResetSynchronization()
        => _ = Interlocked.Exchange(ref s_offsetTicks, 0L);

    private static void ValidateOffsetInRange(long rawTicks, long offsetTicks, string paramName)
    {
        if (offsetTicks > DateTime.MaxValue.Ticks - rawTicks ||
            offsetTicks < DateTime.MinValue.Ticks - rawTicks)
        {
            throw new ArgumentOutOfRangeException(paramName, "Resulting UTC timestamp falls outside the valid DateTime range.");
        }
    }

    internal static long ScaleStopwatchTicksToDateTimeTicks(long elapsedTicks, long frequency)
        => ScaleTimestamp(elapsedTicks, TimeSpan.TicksPerSecond, frequency);

    /// <summary>
    /// <c>timestamp * unitsPerSecond / frequency</c> for a timestamp that is not negative, without the 128-bit division:
    /// whole seconds and the remainder are scaled apart.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ScaleTimestamp(long timestamp, long unitsPerSecond, long frequency)
    {
        // The remainder is below the frequency. Above this limit remainder * unitsPerSecond could leave 64 bits.
        if (frequency > long.MaxValue / unitsPerSecond)
        {
            return (long)((Int128)timestamp * unitsPerSecond / frequency);
        }

        (long seconds, long remainder) = Math.DivRem(timestamp, frequency);
        return (seconds * unitsPerSecond) + (remainder * unitsPerSecond / frequency);
    }

    private static long GetUnsynchronizedUtcTicks()
        => s_utcBaseTicks + ScaleStopwatchTicksToDateTimeTicks(s_utcStopwatch.ElapsedTicks, Stopwatch.Frequency);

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
