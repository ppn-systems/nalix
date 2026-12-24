// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;

namespace Nalix.Framework.Memory.Internal.PoolTypes;

/// <summary>The rents and returns of one pooled type, or several together.</summary>
/// <param name="Returns">Objects handed back, those the pool refused because it was full included.</param>
/// <param name="Hits">Rents served by an object that was pooled.</param>
/// <param name="Misses">Rents that had to create the object.</param>
internal readonly record struct TypeCounts(long Returns, long Hits, long Misses)
{
    /// <summary>Every get is a hit or a miss.</summary>
    public long Gets => this.Hits + this.Misses;

    /// <summary>The percentage of the gets that were hits.</summary>
    public double HitRate => this.PercentageOfGets(this.Hits);

    /// <summary>The percentage of the gets that were misses.</summary>
    public double MissRate => this.PercentageOfGets(this.Misses);

    public TypeCounts Plus(in TypeCounts other) => new(this.Returns + other.Returns, this.Hits + other.Hits, this.Misses + other.Misses);

    /// <summary>These counts without those of <paramref name="baseline"/>, never below zero.</summary>
    public TypeCounts Since(in TypeCounts baseline)
        => new(
            Math.Max(0, this.Returns - baseline.Returns),
            Math.Max(0, this.Hits - baseline.Hits),
            Math.Max(0, this.Misses - baseline.Misses));

    private double PercentageOfGets(long part) => this.Gets > 0 ? part / (double)this.Gets * 100.0 : 0.0;
}

/// <summary>Everything one type pool counted.</summary>
/// <param name="Traffic">The rents and returns.</param>
/// <param name="Preallocated">Objects put in by preallocation.</param>
/// <param name="Dropped">Returned objects refused because the pool was full.</param>
/// <param name="Out">All rents minus all returns, never reset.</param>
internal readonly record struct PoolCounts(TypeCounts Traffic, long Preallocated, long Dropped, long Out)
{
    /// <summary>Every miss creates an object, and so does preallocation.</summary>
    public long Created => this.Traffic.Misses + this.Preallocated;

    /// <summary>The objects currently checked out.</summary>
    public long Outstanding => Math.Max(0, this.Out);

    public PoolCounts Plus(in PoolCounts other)
        => new(
            this.Traffic.Plus(other.Traffic),
            this.Preallocated + other.Preallocated,
            this.Dropped + other.Dropped,
            this.Out + other.Out);

    /// <summary>
    /// These figures without those of <paramref name="baseline"/>. <see cref="Out"/> stays: what is checked out does
    /// not start again with a reset.
    /// </summary>
    public PoolCounts Since(in PoolCounts baseline)
        => new(
            this.Traffic.Since(baseline.Traffic),
            Math.Max(0, this.Preallocated - baseline.Preallocated),
            Math.Max(0, this.Dropped - baseline.Dropped),
            this.Out);
}
