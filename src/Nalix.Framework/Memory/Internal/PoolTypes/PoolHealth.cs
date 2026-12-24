// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Framework.Memory.Internal.PoolTypes;

/// <summary>What a health check decided about one window of a pool's gets.</summary>
internal enum PoolVerdict
{
    /// <summary>No window of the pool had enough gets to be judged yet.</summary>
    NotJudged,

    /// <summary>Few enough misses.</summary>
    Passed,

    /// <summary>Too many misses, excused because the pool was still below its capacity.</summary>
    Excused,

    /// <summary>Too many misses.</summary>
    Failed,
}

/// <summary>The health of one pool, and the rules that decide it.</summary>
/// <param name="ConsecutiveFailures">The judged windows failed in a row.</param>
/// <param name="LastVerdict">The verdict on the last judged window.</param>
internal readonly record struct PoolHealth(int ConsecutiveFailures, PoolVerdict LastVerdict)
{
    /// <summary>A window with fewer gets than this is not judged.</summary>
    public const int MinimumSample = 32;

    private const double FailureThreshold = 0.1;
    private const int UnhealthyAfter = 2;

    /// <summary>Gets whether the pool failed at least two checks in a row.</summary>
    public bool IsUnhealthy => this.ConsecutiveFailures >= UnhealthyAfter;

    /// <summary>Judges a window of at least <see cref="MinimumSample"/> gets.</summary>
    public static PoolVerdict Judge(double missRate, long created, int maxCapacity)
    {
        if (missRate <= FailureThreshold)
        {
            return PoolVerdict.Passed;
        }

        bool belowCapacity = maxCapacity > 0 && created <= maxCapacity;
        return belowCapacity ? PoolVerdict.Excused : PoolVerdict.Failed;
    }

    /// <summary>Gets the status shown for a pool with these lifetime counts.</summary>
    public string Status(long gets, long misses)
    {
        if (this.IsUnhealthy)
        {
            return "Unhealthy";
        }

        if (this.ConsecutiveFailures > 0)
        {
            return "Fail (1)";
        }

        bool warming = this.LastVerdict == PoolVerdict.NotJudged
            ? misses > 0 && (gets < MinimumSample || misses / (double)gets > FailureThreshold)
            : this.LastVerdict == PoolVerdict.Excused;
        return warming ? "Warming" : "OK";
    }
}
