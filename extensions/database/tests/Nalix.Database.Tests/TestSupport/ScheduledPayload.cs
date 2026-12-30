// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Tests.TestSupport;

public readonly struct ScheduledPayload
{
    public uint GuildId { get; init; }

    public int Bonus { get; init; }
}
