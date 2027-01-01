// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Numbers the accesses to pages, so that the least recently used one can be found.
/// </summary>
/// <remarks>
/// It is one clock for the pages of all tables, because eviction compares them with each other. It must not be a static field of
/// <see cref="DataPage{TRow}"/>: every row type would then have a clock of its own.
/// </remarks>
internal static class PageAccessClock
{
    private static long s_current;

    /// <summary>Gets the number of the newest access.</summary>
    public static long Current => Volatile.Read(ref s_current);

    /// <summary>Returns the number of a new access. It is greater than all before it.</summary>
    public static long Advance() => Interlocked.Increment(ref s_current);
}
