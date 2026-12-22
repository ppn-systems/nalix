// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Nalix.Network.Internal.Security;

/// <summary>
/// Sliding-window bookkeeping shared by the per-IP and the per-subnet attempt queues.
/// </summary>
internal static class AttemptWindow
{
    /// <summary>Removes timestamps outside the rate-window. The caller holds the lock that protects the queue.</summary>
    /// <param name="timestamps">The attempt times, oldest first.</param>
    /// <param name="nowTicks">The current time.</param>
    /// <param name="windowTicks">The length of the rate-window.</param>
    /// <param name="limit">The attempt limit the queue is compared against; the queue is capped at four times this value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Trim(Queue<long> timestamps, long nowTicks, long windowTicks, int limit)
    {
        long cutoff = nowTicks - windowTicks;

        while (timestamps.TryPeek(out long oldest) && oldest < cutoff)
        {
            _ = timestamps.Dequeue();
        }

        int hardCap = (int)Math.Min((long)limit * 4, int.MaxValue);
        while (timestamps.Count > hardCap)
        {
            _ = timestamps.Dequeue();
        }
    }
}
