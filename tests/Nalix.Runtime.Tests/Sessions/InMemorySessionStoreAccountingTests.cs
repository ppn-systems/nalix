// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Environment.Time;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Sessions;

/// <summary>Every stored session is either active or counted under the one way it left the store.</summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class InMemorySessionStoreAccountingTests
{
    private sealed record Counts(long Active, long Stored, long Consumed, long Expired, long Evicted, long Replaced, long Discarded);

    [Fact]
    public async Task WriteReportData_AfterEachWayOfLeaving_CountsEachSessionOnce()
    {
        InMemorySessionStore store = new();
        await StoreAsync(store, 1);
        await StoreAsync(store, 1);
        await StoreAsync(store, 2);
        await StoreAsync(store, 3);
        await StoreAsync(store, 4, expired: true);
        await StoreAsync(store, 5, expired: true);
        await StoreAsync(store, 6);

        (await store.ConsumeAsync(2)).Dispose();
        (await store.ConsumeAsync(4)).Dispose();
        store.Discard(3);
        store.Discard(5);
        store.Discard(99);

        Assert.Equal(new Counts(Active: 2, Stored: 7, Consumed: 1, Expired: 2, Evicted: 0, Replaced: 1, Discarded: 1), Read(store));
    }

    [Fact]
    public async Task StoreAsync_WithTheSameEntryAgain_CountsNothing()
    {
        InMemorySessionStore store = new();
        SessionEntry entry = NewEntry(1, expired: false);

        await store.StoreAsync(entry);
        await store.StoreAsync(entry);

        Assert.Equal(new Counts(1, 1, 0, 0, 0, 0, 0), Read(store));
    }

    [Fact]
    public async Task StoreAsync_WhenOneSessionIsPushedOut_CountsAnEviction()
    {
        InMemorySessionStore store = new() { MaxSessions = 2 };

        await StoreAsync(store, 1);
        await StoreAsync(store, 2);
        await StoreAsync(store, 3);

        Assert.Equal(new Counts(Active: 2, Stored: 3, Consumed: 0, Expired: 0, Evicted: 1, Replaced: 0, Discarded: 0), Read(store));
    }

    [Fact]
    public async Task StoreAsync_WhenManySessionsArePushedOut_CountsEachEviction()
    {
        InMemorySessionStore store = new();
        for (ulong token = 1; token <= 10; token++)
        {
            await StoreAsync(store, token);
        }

        store.MaxSessions = 4;
        await StoreAsync(store, 11);

        Assert.Equal(new Counts(Active: 4, Stored: 11, Consumed: 0, Expired: 0, Evicted: 7, Replaced: 0, Discarded: 0), Read(store));
    }

    [Fact]
    public async Task StoreAsync_WhenAtCapacityWithAnExpiredSession_CountsItAsExpired()
    {
        InMemorySessionStore store = new() { MaxSessions = 2 };

        await StoreAsync(store, 1, expired: true);
        await StoreAsync(store, 2);
        await StoreAsync(store, 3);

        Assert.Equal(new Counts(Active: 2, Stored: 3, Consumed: 0, Expired: 1, Evicted: 0, Replaced: 0, Discarded: 0), Read(store));
    }

    [Fact]
    public async Task WriteReportData_AfterConcurrentUse_BalancesAndStaysValid()
    {
        const int Workers = 8;
        const int Operations = 4_000;
        InMemorySessionStore store = new() { MaxSessions = 64 };
        using CancellationTokenSource done = new();

        // Reads the report for as long as the workers run; every read parses it.
        Task<int> reader = Task.Run(() =>
        {
            int reports = 0;
            do
            {
                Counts counts = Read(store);
                Assert.True(new[] { counts.Active, counts.Stored, counts.Consumed, counts.Expired, counts.Evicted, counts.Replaced, counts.Discarded }
                    .All(static value => value >= 0));
                reports++;
            }
            while (!done.IsCancellationRequested);
            return reports;
        });

        Task[] workers = Enumerable.Range(0, Workers).Select(worker => Task.Run(async () =>
        {
            Random random = new(20261224 + worker);
            for (int i = 0; i < Operations; i++)
            {
                ulong token = (ulong)random.Next(1, 200);
                switch (random.Next(5))
                {
                    case 0:
                        store.Discard(token);
                        break;
                    case 1:
                        (await store.ConsumeAsync(token)).Dispose();
                        break;
                    case 2:
                        await StoreAsync(store, token, expired: true);
                        break;
                    default:
                        await StoreAsync(store, token);
                        break;
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);
        await done.CancelAsync();
        Assert.True(await reader > 0);

        Counts final = Read(store);
        Assert.Equal(final.Stored, final.Active + final.Consumed + final.Expired + final.Evicted + final.Replaced + final.Discarded);
        Assert.All(new[] { final.Consumed, final.Expired, final.Evicted, final.Replaced, final.Discarded }, static value => Assert.True(value > 0));
    }

    private static ValueTask StoreAsync(InMemorySessionStore store, ulong token, bool expired = false)
        => store.StoreAsync(NewEntry(token, expired));

    private static SessionEntry NewEntry(ulong token, bool expired)
        => new(new SessionSnapshot
        {
            SessionToken = token,
            ExpiresAtUnixMilliseconds = expired ? 1 : Clock.UnixMillisecondsNow() + 600_000 + (long)token,
        }, token);

    private static Counts Read(InMemorySessionStore store)
    {
        JsonElement report = SessionReport.Read(store);
        return new Counts(
            report.GetProperty("ActiveSessions").GetInt64(),
            report.GetProperty("TotalStored").GetInt64(),
            report.GetProperty("TotalConsumed").GetInt64(),
            report.GetProperty("TotalExpired").GetInt64(),
            report.GetProperty("TotalEvicted").GetInt64(),
            report.GetProperty("TotalReplaced").GetInt64(),
            report.GetProperty("TotalDiscarded").GetInt64());
    }
}
