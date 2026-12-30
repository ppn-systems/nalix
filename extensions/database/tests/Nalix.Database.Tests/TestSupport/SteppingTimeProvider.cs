// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Tests.TestSupport;

public sealed class SteppingTimeProvider(DateTimeOffset initial) : TimeProvider
{
    private DateTimeOffset _now = initial;

    public void AdvanceMilliseconds(long ms) => _now = _now.AddMilliseconds(ms);

    public override DateTimeOffset GetUtcNow() => _now;
}
