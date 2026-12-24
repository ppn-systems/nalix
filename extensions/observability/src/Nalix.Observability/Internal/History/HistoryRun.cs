// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The monotonic time line of one run (one recorder instance), from which each sample's elapsed value comes.
/// </summary>
/// <param name="Clock">
/// The monotonic time of the last written sample, advanced by exactly the elapsed values written so that they add
/// up to the length of the run; <see langword="null"/> before the first.
/// </param>
internal readonly record struct HistoryRun(long? Clock)
{
    /// <summary>0 for the first sample of the run, at least 1 for a later one, even if the clock has not moved.</summary>
    public uint ElapsedAt(long monotonicMs) => this.Clock is long last ? (uint)Math.Clamp(monotonicMs - last, 1, uint.MaxValue) : 0;

    /// <summary>The run after a sample taken at <paramref name="monotonicMs"/> has been written.</summary>
    public HistoryRun After(long monotonicMs) => new(this.Clock is long last ? last + this.ElapsedAt(monotonicMs) : monotonicMs);
}
