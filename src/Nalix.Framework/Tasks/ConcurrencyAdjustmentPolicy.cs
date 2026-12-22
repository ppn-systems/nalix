// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;

namespace Nalix.Framework.Tasks;

/// <summary>
/// Decides from CPU readings when the global worker limit should move by one, with hysteresis: a change needs the same
/// verdict several readings in a row. Not thread-safe; the concurrency monitor is its only caller.
/// </summary>
/// <param name="highThreshold">The usage in percent above which the limit goes down.</param>
/// <param name="lowThreshold">The usage in percent below which the limit goes up.</param>
/// <param name="requiredStreak">The number of consecutive readings a change needs.</param>
internal sealed class ConcurrencyAdjustmentPolicy(double highThreshold, double lowThreshold, int requiredStreak)
{
    private readonly double _highThreshold = highThreshold;
    private readonly double _lowThreshold = lowThreshold;
    private readonly int _requiredStreak = requiredStreak;

    private int _lowCpuStreak;
    private int _highCpuStreak;

    /// <summary>
    /// Records one CPU reading and returns the limit to use from now on.
    /// </summary>
    /// <param name="cpuUsage">The CPU usage in percent.</param>
    /// <param name="currentLimit">The limit in use.</param>
    /// <param name="maxLimit">The highest limit allowed.</param>
    /// <returns><paramref name="currentLimit"/>, or the limit one step away from it.</returns>
    internal int NextLimit(double cpuUsage, int currentLimit, int maxLimit)
    {
        // --- Hysteresis: tích streak, chỉ hành động khi đủ N lần liên tiếp ---
        if (cpuUsage > _highThreshold && currentLimit > 1)
        {
            _lowCpuStreak = 0;
            _highCpuStreak++;

            if (_highCpuStreak >= _requiredStreak)
            {
                _highCpuStreak = 0; // reset sau khi hành động
                return Math.Max(1, currentLimit - 1);
            }
        }
        else if (cpuUsage < _lowThreshold && currentLimit < maxLimit)
        {
            _highCpuStreak = 0;
            _lowCpuStreak++;

            if (_lowCpuStreak >= _requiredStreak)
            {
                _lowCpuStreak = 0; // reset sau khi hành động
                return Math.Min(maxLimit, currentLimit + 1);
            }
        }
        else
        {
            // CPU trong vùng ổn định -> reset cả hai streak
            _highCpuStreak = 0;
            _lowCpuStreak = 0;
        }

        return currentLimit;
    }
}
