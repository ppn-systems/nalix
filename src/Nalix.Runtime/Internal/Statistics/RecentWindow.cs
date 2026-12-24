// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>
/// The recent window the percentiles of a report cover: what each handler has counted since one of the last two
/// rotations.
/// </summary>
/// <remarks>
/// The window is kept as two snapshots of the bucket counts. An advance that finds the newer one older than
/// <see cref="s_rotation"/> drops the older one and takes a new one, so while reports are read the window is between
/// one and two rotations long. Nothing is done for it in the packet path. Not thread-safe: the caller serializes it.
/// </remarks>
internal sealed class RecentWindow
{
    private static readonly TimeSpan s_rotation = TimeSpan.FromSeconds(60);

    private readonly Dictionary<HandlerStatistics, Baseline> _baselines = [];

    private TimeProvider _clock = TimeProvider.System;
    private long _olderTimestamp;
    private long _newerTimestamp;
    private bool _rotating;

    public RecentWindow() => _olderTimestamp = _newerTimestamp = _clock.GetTimestamp();

    /// <summary>Gets or sets the clock of the window. Setting it starts the window again.</summary>
    public TimeProvider Clock
    {
        get => _clock;
        set
        {
            _clock = value;
            _olderTimestamp = _newerTimestamp = value.GetTimestamp();
            _baselines.Clear();
        }
    }

    /// <summary>Moves the window to the present, rotating it when that is due, and returns its length.</summary>
    public TimeSpan Advance()
    {
        long now = _clock.GetTimestamp();
        _rotating = _clock.GetElapsedTime(_newerTimestamp, now) >= s_rotation;
        if (_rotating)
        {
            _olderTimestamp = _newerTimestamp;
            _newerTimestamp = now;
        }

        return _clock.GetElapsedTime(_olderTimestamp, now);
    }

    /// <summary>
    /// Turns the bucket counts a handler has now into the ones that fall in the window. Call it once for each handler
    /// after every <see cref="Advance"/>.
    /// </summary>
    public void Restrict(HandlerStatistics handler, Span<long> counts)
    {
        if (!_baselines.TryGetValue(handler, out Baseline? baseline))
        {
            _baselines.Add(handler, baseline = new Baseline());
        }

        if (_rotating)
        {
            baseline.Rotate(counts);
        }

        for (int i = 0; i < counts.Length; i++)
        {
            counts[i] -= baseline.Older[i];
        }
    }

    /// <summary>The bucket counts of a handler at the last two rotations.</summary>
    private sealed class Baseline
    {
        private long[] _newer = new long[LatencyHistogram.BucketCount];

        public long[] Older { get; private set; } = new long[LatencyHistogram.BucketCount];

        public void Rotate(ReadOnlySpan<long> current)
        {
            (this.Older, _newer) = (_newer, this.Older);
            current.CopyTo(_newer);
        }
    }
}
