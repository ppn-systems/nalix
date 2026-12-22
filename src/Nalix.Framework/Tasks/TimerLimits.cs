// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;

namespace Nalix.Framework.Tasks;

/// <summary>
/// Limits of the .NET timers that the task manager waits on.
/// </summary>
internal static class TimerLimits
{
    /// <summary>
    /// Longest wait that Task.Delay, CancellationTokenSource.CancelAfter and PeriodicTimer accept (0xFFFFFFFE ms, about 49.7 days).
    /// </summary>
    internal static TimeSpan MaxDuration { get; } = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);
}
