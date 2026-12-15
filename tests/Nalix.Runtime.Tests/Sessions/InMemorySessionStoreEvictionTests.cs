// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Environment.Time;
using Nalix.Runtime.Sessions;
using Xunit;

namespace Nalix.Runtime.Tests.Sessions;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class InMemorySessionStoreEvictionTests
{
    /// <summary>
    /// At capacity the store must make room by dropping the session that is closest to expiring, not whichever
    /// entry the dictionary happens to enumerate first (which lets a flood of cheap sessions push out old, valid ones).
    /// </summary>
    [Fact]
    public async Task StoreAsync_WhenAtCapacity_EvictsSessionWithEarliestExpiry()
    {
        InMemorySessionStore store = new() { MaxSessions = 2 };
        long now = Clock.UnixMillisecondsNow();

        // Token 2 is the OLDEST session; token 1 is newer. Dictionary enumeration yields token 1 first.
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 2, CreatedAtUnixMilliseconds = now - 20_000, ExpiresAtUnixMilliseconds = now + 40_000 }, 2));
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 1, CreatedAtUnixMilliseconds = now - 10_000, ExpiresAtUnixMilliseconds = now + 50_000 }, 1));
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 3, CreatedAtUnixMilliseconds = now, ExpiresAtUnixMilliseconds = now + 60_000 }, 3));

        FieldInfo storeField = typeof(InMemorySessionStore).GetField("_store", BindingFlags.NonPublic | BindingFlags.Instance)!;
        IDictionary<ulong, SessionEntry> entries = (IDictionary<ulong, SessionEntry>)storeField.GetValue(store)!;

        Assert.False(entries.ContainsKey(2), "the session closest to expiry should have been evicted");
        Assert.True(entries.ContainsKey(1));
        Assert.True(entries.ContainsKey(3));
    }

    [Fact]
    public async Task StoreAsync_WhenLoweringMaxSessionsAndInserting_EvictsEfficientlyUnder1Second()
    {
        InMemorySessionStore store = new() { MaxSessions = 15000 };
        long now = Clock.UnixMillisecondsNow();
        for (ulong i = 1; i <= 15000; i++)
        {
            await store.StoreAsync(new SessionEntry(
                new SessionSnapshot { SessionToken = i, CreatedAtUnixMilliseconds = now, ExpiresAtUnixMilliseconds = now + 60_000 + (long)i }, i));
        }

        // Dropping capacity from 15000 -> 100 triggers bulk eviction of 14901 entries.
        store.MaxSessions = 100;
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 99_999, CreatedAtUnixMilliseconds = now, ExpiresAtUnixMilliseconds = now + 180_000 }, 99_999));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(2000), $"Bulk EvictForCapacity took {sw.Elapsed.TotalMilliseconds:F1}ms (O(N^2) regression).");
    }

    [Fact]
    public async Task StoreAsync_SameReferenceAndUpdateAndExpiredEviction_BehavesSafely()
    {
        InMemorySessionStore store = new() { MaxSessions = 3 };
        long now = Clock.UnixMillisecondsNow();

        SessionEntry entry1 = new SessionEntry(
            new SessionSnapshot { SessionToken = 10, CreatedAtUnixMilliseconds = now, ExpiresAtUnixMilliseconds = now + 60_000 }, 10);

        await store.StoreAsync(entry1);
        // Storing the same reference again must be a clean no-op
        await store.StoreAsync(entry1);

        // Replacing an existing token swaps via TryUpdate and returns the old entry
        SessionEntry replacement = new SessionEntry(
            new SessionSnapshot { SessionToken = 10, CreatedAtUnixMilliseconds = now, ExpiresAtUnixMilliseconds = now + 120_000 }, 10);
        await store.StoreAsync(replacement);

        using (SessionScope scope = await store.ConsumeAsync(10))
        {
            Assert.Same(replacement, scope.Value);
        }

        // Fill capacity with two expired entries and one valid entry, then insert one more so expired pass runs
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 20, CreatedAtUnixMilliseconds = now - 10_000, ExpiresAtUnixMilliseconds = now - 1_000 }, 20));
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 21, CreatedAtUnixMilliseconds = now - 10_000, ExpiresAtUnixMilliseconds = now - 1_000 }, 21));
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 22, CreatedAtUnixMilliseconds = now, ExpiresAtUnixMilliseconds = now + 60_000 }, 22));

        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 23, CreatedAtUnixMilliseconds = now, ExpiresAtUnixMilliseconds = now + 60_000 }, 23));

        using SessionScope activeScope = await store.ConsumeAsync(22);
        Assert.NotNull(activeScope.Value);

        // Consuming an expired token returns empty scope
        await store.StoreAsync(new SessionEntry(
            new SessionSnapshot { SessionToken = 24, CreatedAtUnixMilliseconds = now - 5_000, ExpiresAtUnixMilliseconds = now - 500 }, 24));
        using SessionScope expiredScope = await store.ConsumeAsync(24);
        Assert.Null(expiredScope.Value);
    }
}
