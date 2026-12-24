// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Numerics;

namespace Nalix.Network.Internal;

/// <summary>
/// How long a socket loop waits after several failures in a row: 10 ms more per failure, at most one second.
/// Not thread safe; each worker owns its instance.
/// </summary>
internal sealed class ErrorBackoff
{
    private const int StepMilliseconds = 10;
    private const int MaxMilliseconds = 1000;

    private int _failures;

    /// <summary>Failures in a row since the last success.</summary>
    public int Failures => _failures;

    /// <summary>Whether the last failure is worth an event: the 1st, 2nd, 4th, 8th, … in a row.</summary>
    public bool IsReportDue => BitOperations.IsPow2(_failures);

    /// <summary>Counts one failure and returns the delay before the next attempt, in milliseconds.</summary>
    public int RecordFailure()
    {
        // Saturates instead of wrapping around, however long the failures last.
        if (_failures < int.MaxValue)
        {
            _failures++;
        }

        return Math.Min(_failures, MaxMilliseconds / StepMilliseconds) * StepMilliseconds;
    }

    /// <summary>Starts over after a success.</summary>
    public void Reset() => _failures = 0;
}
