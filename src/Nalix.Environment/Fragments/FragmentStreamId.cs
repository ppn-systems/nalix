// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Environment.Fragments;

/// <summary>
/// Thread-safe generator for <see cref="FragmentHeader.StreamId"/>.
/// Automatically wraps around to 1 after 65,535. StreamId = 0 is reserved/invalid.
/// </summary>
public static class FragmentStreamId
{
    private static uint s_counter;

    /// <summary>
    /// Allocates the next StreamId in a thread-safe way. Never returns 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Next()
    {
        ushort id;

        // StreamId = 0 is invalid — skip over it to the next counter value.
        do
        {
            id = (ushort)Interlocked.Increment(ref s_counter);
        }
        while (id == 0);

        return id;
    }
}

