// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal;

/// <summary>
/// What the last garbage collection left behind. Before the first one there is nothing to report: the runtime
/// answers zeros, which are not measurements.
/// </summary>
internal readonly record struct LastCollection
{
    public long HeapSizeBytes { get; init; }

    public long CommittedBytes { get; init; }

    public long FragmentedBytes { get; init; }

    /// <summary>Gets the share of time paused since the process started, not since the last collection.</summary>
    public double PauseTimePercent { get; init; }

    public long Gen0SizeBytes { get; init; }

    public long Gen1SizeBytes { get; init; }

    public long Gen2SizeBytes { get; init; }

    public long LohSizeBytes { get; init; }

    public long PohSizeBytes { get; init; }

    public long MemoryLoadBytes { get; init; }

    public double PauseMs { get; init; }

    public long PinnedObjects { get; init; }

    public long FinalizationPending { get; init; }

    /// <summary>Returns the figures of <paramref name="info"/>, or <see langword="null"/> when it describes no collection.</summary>
    public static LastCollection? From(GCMemoryInfo info) => From(info.Index, info);

    /// <summary>
    /// As <see cref="From(GCMemoryInfo)"/>, for the collection numbered <paramref name="index"/>. Collections are
    /// numbered from 1; index 0 stands for "none yet".
    /// </summary>
    public static LastCollection? From(long index, GCMemoryInfo info)
    {
        if (index <= 0)
        {
            return null;
        }

        ReadOnlySpan<GCGenerationInfo> generations = info.GenerationInfo;
        return new LastCollection
        {
            HeapSizeBytes = info.HeapSizeBytes,
            CommittedBytes = info.TotalCommittedBytes,
            FragmentedBytes = info.FragmentedBytes,
            PauseTimePercent = info.PauseTimePercentage,
            Gen0SizeBytes = generations[0].SizeAfterBytes,
            Gen1SizeBytes = generations[1].SizeAfterBytes,
            Gen2SizeBytes = generations[2].SizeAfterBytes,
            LohSizeBytes = generations[3].SizeAfterBytes,
            PohSizeBytes = generations[4].SizeAfterBytes,
            MemoryLoadBytes = info.MemoryLoadBytes,
            PauseMs = TotalPauseMs(info.PauseDurations),
            PinnedObjects = info.PinnedObjectsCount,
            FinalizationPending = info.FinalizationPendingCount,
        };
    }

    /// <summary>A background collection pauses twice, so the pause of a collection is the sum of both.</summary>
    public static double TotalPauseMs(ReadOnlySpan<TimeSpan> pauses)
    {
        double total = 0;
        foreach (TimeSpan pause in pauses)
        {
            total += pause.TotalMilliseconds;
        }

        return total;
    }
}
