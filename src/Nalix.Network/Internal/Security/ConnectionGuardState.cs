// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Network.RateLimiting;

namespace Nalix.Network.Internal.Security;

/// <summary>
/// The settings and counters of a <see cref="ConnectionGuard"/> at one moment, as shown in its reports.
/// </summary>
internal readonly struct ConnectionGuardState
{
    public int MaxPerEndpoint { get; init; }
    public TimeSpan CleanupInterval { get; init; }
    public TimeSpan InactivityThreshold { get; init; }

    public int TrackedEndpoints { get; init; }
    public int PeakTrackedEndpoints { get; init; }
    public int TrackedSubnetsV4 { get; init; }
    public int TrackedSubnetsV6 { get; init; }

    public int TotalConcurrent { get; init; }
    public long TotalAttempts { get; init; }
    public long TotalRejections { get; init; }
    public long TotalCleaned { get; init; }

    public int GlobalConnections { get; init; }
    public int PeakGlobalConnections { get; init; }
    public int MaxGlobalConnections { get; init; }

    /// <summary>Smoothed connection attempts per second.</summary>
    public double AttemptRate { get; init; }
    public byte CurrentDifficulty { get; init; }

    /// <summary>Whether the load is high enough for the tightened per-endpoint limits.</summary>
    public bool AdaptiveActive { get; init; }
}
