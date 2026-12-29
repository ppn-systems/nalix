// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Storage;

/// <summary>
/// Provides a deterministic or wall-clock time source for the database core.
/// </summary>
public interface IDatabaseClock
{
    /// <summary>
    /// Gets the current UTC timestamp in Unix milliseconds.
    /// </summary>
    long UtcNowUnixMilliseconds { get; }
}
