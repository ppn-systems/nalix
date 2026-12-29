// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Storage;

/// <summary>
/// Wall-clock implementation of <see cref="IDatabaseClock"/> backed by <see cref="DateTimeOffset.UtcNow"/>.
/// </summary>
public sealed class SystemDatabaseClock : IDatabaseClock
{
    /// <summary>
    /// Gets the shared singleton instance of <see cref="SystemDatabaseClock"/>.
    /// </summary>
    public static SystemDatabaseClock Instance { get; } = new();

    private SystemDatabaseClock()
    {
    }

    /// <inheritdoc/>
    public long UtcNowUnixMilliseconds => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
