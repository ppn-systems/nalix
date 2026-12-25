// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;

namespace Nalix.Observability.Internal;

/// <summary>
/// When the process started, and for how long it has run. The wall clock is read once; from then on the uptime
/// counts with the monotonic clock, so a correction of the wall clock does not change it.
/// </summary>
internal sealed class ProcessStart
{
    private readonly TimeProvider _clock;
    private readonly TimeSpan _ranBefore;
    private readonly long _anchor;

    public ProcessStart(TimeProvider clock, DateTimeOffset startedAt)
    {
        _clock = clock;
        _anchor = clock.GetTimestamp();
        TimeSpan ran = clock.GetUtcNow() - startedAt;
        _ranBefore = ran > TimeSpan.Zero ? ran : TimeSpan.Zero;
        this.StartedAt = startedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Gets the start time, UTC, ISO 8601.</summary>
    public string StartedAt { get; }

    /// <summary>Gets the milliseconds since the process started.</summary>
    public long UptimeMs => (long)(_ranBefore + _clock.GetElapsedTime(_anchor)).TotalMilliseconds;

    public static ProcessStart OfThisProcess()
    {
        using Process process = Process.GetCurrentProcess();
        return new ProcessStart(TimeProvider.System, new DateTimeOffset(process.StartTime.ToUniversalTime()));
    }
}
