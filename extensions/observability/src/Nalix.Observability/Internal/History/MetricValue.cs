// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The value of one metric at one time, as the history holds it: a number, or unknown (NaN).
/// </summary>
internal readonly record struct MetricValue(double Number)
{
    /// <summary>
    /// 2^24, from where a 32-bit float no longer holds every whole number: the history keeps whole numbers exact
    /// from here on, and a query answers figures as whole numbers from here on.
    /// </summary>
    public const double WideFrom = 16_777_216;

    public static MetricValue Unknown => new(double.NaN);

    public bool IsKnown => !double.IsNaN(this.Number);

    /// <summary>
    /// Gets a value indicating whether a 64-bit float is needed: a whole number of <see cref="WideFrom"/> or more
    /// in absolute size that a 32-bit float cannot hold exactly.
    /// </summary>
    public bool IsWide
        => Math.Abs(this.Number) >= WideFrom && this.Number == Math.Truncate(this.Number) && (float)this.Number != this.Number;

    /// <summary>What the history keeps of a measurement: 32-bit precision unless wide; unknown when not finite.</summary>
    public static MetricValue Measured(double number)
    {
        MetricValue exact = new(number);
        return !double.IsFinite(number) ? Unknown : exact.IsWide ? exact : new MetricValue((float)number);
    }
}
