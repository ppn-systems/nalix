// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>
/// A clock the test moves by hand: a monotonic timestamp in ticks and a wall clock that may jump on its own.
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private long _ticks;

    public DateTimeOffset UtcNow { get; set; } = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _ticks;

    public override DateTimeOffset GetUtcNow() => this.UtcNow;

    public void Advance(TimeSpan by) => _ticks += by.Ticks;
}
