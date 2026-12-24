// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Environment.Time;
using Nalix.Framework.Tasks;

namespace Nalix.Runtime.Sessions;

/// <summary>
/// An in-memory implementation of <see cref="ISessionStore"/> backed by a <see cref="ConcurrentDictionary{TKey,TValue}"/>.
/// Suitable for single-node deployments. For distributed scenarios, replace with a Redis-backed store.
/// </summary>
/// <remarks>
/// <para>The numbers of the report:</para>
/// <list type="bullet">
/// <item><description><c>ActiveSessions</c>: sessions held now, including expired ones not yet removed.</description></item>
/// <item><description><c>TotalStored</c>: sessions put into the store, each replacement included.</description></item>
/// <item><description><c>TotalConsumed</c>: sessions handed out by <see cref="ConsumeAsync"/>.</description></item>
/// <item><description><c>TotalExpired</c>: sessions removed after their time had passed.</description></item>
/// <item><description><c>TotalEvicted</c>: sessions pushed out by <see cref="MaxSessions"/> before they expired.</description></item>
/// <item><description><c>TotalReplaced</c>: sessions overwritten by a newer save of the same token.</description></item>
/// <item><description><c>TotalDiscarded</c>: sessions removed by the library's own clean-up.</description></item>
/// </list>
/// <para>
/// At rest, <c>TotalStored</c> is the sum of <c>ActiveSessions</c>, <c>TotalConsumed</c>, <c>TotalExpired</c>,
/// <c>TotalEvicted</c>, <c>TotalReplaced</c> and <c>TotalDiscarded</c>.
/// </para>
/// </remarks>
[Worker(
    $"{TaskNaming.Tags.Service}.{TaskNaming.Tags.Cleanup}.sessions",
    TaskNaming.Tags.Cleanup,
    Tag = TaskNaming.Tags.Cleanup, IdType = 1, RetainForMs = 0)]
public sealed class InMemorySessionStore : ISessionStore, IWorker, IReportable
{
    // Bucketing granularity for the expiry index. Sessions expiring within the
    // same minute share a bucket, so the scavenger only visits buckets that are
    // actually due instead of scanning every live session every pass.
    private const long BucketSpanMilliseconds = 60_000;

    /// <summary>
    /// Default upper bound on active sessions retained in memory.
    /// </summary>
    public const int DefaultMaxSessions = 65_536;

    private readonly ConcurrentDictionary<ulong, SessionEntry> _store = new();

    // expiryBucket (ExpiresAtUnixMilliseconds / BucketSpanMilliseconds) -> session tokens due in that bucket.
    // A stale entry (session consumed/removed, or re-stored with a later expiry) is harmless: the bucket
    // is only ever a hint, the real expiry is re-checked against _store before anything is removed.
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<ulong, byte>> _expiryBuckets = new();

    private readonly Lock[] _tokenLocks = CreateTokenLocks();

    private static Lock[] CreateTokenLocks()
    {
        Lock[] locks = new Lock[64];
        for (int i = 0; i < locks.Length; i++)
        {
            locks[i] = new Lock();
        }
        return locks;
    }

    private int _maxSessions = DefaultMaxSessions;
    private long _totalStored;
    private long _totalConsumed;
    private long _totalExpired;
    private long _totalEvicted;
    private long _totalReplaced;
    private long _totalDiscarded;

    /// <summary>
    /// Gets or sets the maximum number of active sessions retained in memory before capacity eviction occurs.
    /// </summary>
    public int MaxSessions
    {
        get => Volatile.Read(ref _maxSessions);
        set => Volatile.Write(ref _maxSessions, Math.Max(1, value));
    }

    private static long BucketOf(long expiresAtUnixMilliseconds) => expiresAtUnixMilliseconds / BucketSpanMilliseconds;

    private void IndexExpiry(ulong token, long expiresAtUnixMilliseconds)
        => _expiryBuckets.GetOrAdd(BucketOf(expiresAtUnixMilliseconds), static _ => new ConcurrentDictionary<ulong, byte>())[token] = 1;

    /// <summary>
    /// Executes the scavenging loop. This method is intended to be called by a <see cref="ITaskManager"/> worker.
    /// </summary>
    public async ValueTask ExecuteAsync(IWorkerContext context, CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMinutes(1));

        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            context?.Beat();

            try
            {
                await SCAVENGE_ASYNC(this, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // Background cleanup errors should not crash the scavenger worker
            }
        }

        static async ValueTask SCAVENGE_ASYNC(InMemorySessionStore self, CancellationToken cancellationToken)
        {
            long now = Clock.UnixMillisecondsNow();
            long dueBucket = BucketOf(now);
            int count = 0;

            foreach (long bucketKey in self._expiryBuckets.Keys)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (bucketKey > dueBucket || !self._expiryBuckets.TryRemove(bucketKey, out ConcurrentDictionary<ulong, byte>? tokens))
                {
                    continue;
                }

                foreach (ulong token in tokens.Keys)
                {
                    // Bucket membership is only a hint (a session re-stored with a later
                    // expiry may still sit in an earlier bucket) — re-check the live
                    // expiry and re-index it if it hasn't actually expired yet.
                    if (self._store.TryGetValue(token, out SessionEntry? entry))
                    {
                        if (entry.Snapshot.ExpiresAtUnixMilliseconds > now)
                        {
                            self.IndexExpiry(token, entry.Snapshot.ExpiresAtUnixMilliseconds);
                        }
                        else
                        {
                            lock (self._tokenLocks[token & 63])
                            {
                                if (self._store.TryGetValue(token, out SessionEntry? current) &&
                                    ReferenceEquals(current, entry) &&
                                    current.Snapshot.ExpiresAtUnixMilliseconds <= now &&
                                    ((ICollection<KeyValuePair<ulong, SessionEntry>>)self._store).Remove(new KeyValuePair<ulong, SessionEntry>(token, current)))
                                {
                                    _ = Interlocked.Increment(ref self._totalExpired);
                                    current.Return();
                                }
                            }
                        }
                    }

                    if (++count % 1000 == 0)
                    {
                        await Task.Yield();
                    }
                }
            }
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask StoreAsync(SessionEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();

        ulong token = entry.Snapshot.SessionToken;

        int maxSessions = this.MaxSessions;
        if (_store.Count >= maxSessions && !_store.ContainsKey(token))
        {
            this.EvictForCapacity(maxSessions);
        }

        lock (_tokenLocks[token & 63])
        {
            if (_store.TryAdd(token, entry))
            {
                _ = Interlocked.Increment(ref _totalStored);
                this.IndexExpiry(token, entry.Snapshot.ExpiresAtUnixMilliseconds);
                return ValueTask.CompletedTask;
            }

            if (_store.TryGetValue(token, out SessionEntry? current))
            {
                // Already stored this exact reference for the token.
                if (ReferenceEquals(current, entry))
                {
                    return ValueTask.CompletedTask;
                }

                if (_store.TryUpdate(token, entry, current))
                {
                    _ = Interlocked.Increment(ref _totalStored);
                    _ = Interlocked.Increment(ref _totalReplaced);
                    this.IndexExpiry(token, entry.Snapshot.ExpiresAtUnixMilliseconds);
                    current.Return();
                    return ValueTask.CompletedTask;
                }
            }
            else if (_store.TryAdd(token, entry))
            {
                _ = Interlocked.Increment(ref _totalStored);
                this.IndexExpiry(token, entry.Snapshot.ExpiresAtUnixMilliseconds);
                return ValueTask.CompletedTask;
            }
        }

        return ValueTask.CompletedTask;
    }

    private void EvictForCapacity(int maxSessions)
    {
        long now = Clock.UnixMillisecondsNow();

        foreach (KeyValuePair<ulong, SessionEntry> kvp in _store)
        {
            if (kvp.Value.Snapshot.ExpiresAtUnixMilliseconds <= now)
            {
                lock (_tokenLocks[kvp.Key & 63])
                {
                    if (_store.TryGetValue(kvp.Key, out SessionEntry? live) &&
                        ReferenceEquals(live, kvp.Value) &&
                        live.Snapshot.ExpiresAtUnixMilliseconds <= now &&
                        ((ICollection<KeyValuePair<ulong, SessionEntry>>)_store).Remove(new KeyValuePair<ulong, SessionEntry>(kvp.Key, live)))
                    {
                        _ = Interlocked.Increment(ref _totalExpired);
                        live.Return();
                    }
                }

                if (_store.Count < maxSessions)
                {
                    return;
                }
            }
        }

        int currentCount = _store.Count;
        if (currentCount < maxSessions)
        {
            return;
        }

        // Nothing has expired yet: drop the sessions closest to expiring (the oldest ones), never an
        // arbitrary entry, so a flood of new sessions cannot push out long-lived valid ones first.
        int excess = currentCount - maxSessions + 1;
        if (excess == 1)
        {
            KeyValuePair<ulong, SessionEntry> oldest = default;
            bool found = false;

            foreach (KeyValuePair<ulong, SessionEntry> kvp in _store)
            {
                if (!found || kvp.Value.Snapshot.ExpiresAtUnixMilliseconds < oldest.Value.Snapshot.ExpiresAtUnixMilliseconds)
                {
                    oldest = kvp;
                    found = true;
                }
            }

            if (found)
            {
                lock (_tokenLocks[oldest.Key & 63])
                {
                    if (_store.TryGetValue(oldest.Key, out SessionEntry? live) &&
                        ReferenceEquals(live, oldest.Value) &&
                        ((ICollection<KeyValuePair<ulong, SessionEntry>>)_store).Remove(new KeyValuePair<ulong, SessionEntry>(oldest.Key, live)))
                    {
                        this.CountPushedOut(live);
                        live.Return();
                    }
                }
            }

            return;
        }

        // Bulk capacity drop: single O(N log N) snapshot & sort instead of O(N^2) repeated scans.
        List<(ulong Token, long ExpiresAt, SessionEntry Entry)> ordered = new(currentCount);
        foreach (KeyValuePair<ulong, SessionEntry> kvp in _store)
        {
            ordered.Add((kvp.Key, kvp.Value.Snapshot.ExpiresAtUnixMilliseconds, kvp.Value));
        }

        ordered.Sort(static (a, b) => a.ExpiresAt.CompareTo(b.ExpiresAt));

        // ConcurrentDictionary.Count acquires every internal lock; track removals locally instead of polling it.
        int removed = 0;
        for (int i = 0; i < ordered.Count && removed < excess; i++)
        {
            (ulong evictToken, _, SessionEntry evictEntry) = ordered[i];
            lock (_tokenLocks[evictToken & 63])
            {
                if (_store.TryGetValue(evictToken, out SessionEntry? live) &&
                    ReferenceEquals(live, evictEntry) &&
                    ((ICollection<KeyValuePair<ulong, SessionEntry>>)_store).Remove(new KeyValuePair<ulong, SessionEntry>(evictToken, live)))
                {
                    this.CountPushedOut(live);
                    live.Return();
                    removed++;
                }
            }
        }
    }

    // An entry chosen for capacity may have run out of time since the pass that removes expired ones.
    private void CountPushedOut(SessionEntry entry)
    {
        if (entry.Snapshot.ExpiresAtUnixMilliseconds <= Clock.UnixMillisecondsNow())
        {
            _ = Interlocked.Increment(ref _totalExpired);
        }
        else
        {
            _ = Interlocked.Increment(ref _totalEvicted);
        }
    }

    /// <summary>
    /// Removes the session of a token for the library's own clean-up, so that it is not counted as consumed.
    /// </summary>
    internal void Discard(ulong sessionToken)
    {
        lock (_tokenLocks[sessionToken & 63])
        {
            if (!_store.TryGetValue(sessionToken, out SessionEntry? entry) ||
                !((ICollection<KeyValuePair<ulong, SessionEntry>>)_store).Remove(new KeyValuePair<ulong, SessionEntry>(sessionToken, entry)))
            {
                return;
            }

            if (entry.Snapshot.ExpiresAtUnixMilliseconds <= Clock.UnixMillisecondsNow())
            {
                _ = Interlocked.Increment(ref _totalExpired);
            }
            else
            {
                _ = Interlocked.Increment(ref _totalDiscarded);
            }

            entry.Return();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// SEC-33 fix: Uses <c>ConcurrentDictionary.TryRemove</c> for atomic
    /// retrieve-and-remove. Only one concurrent caller can successfully consume a given token.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<SessionScope> ConsumeAsync(ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_tokenLocks[sessionToken & 63])
        {
            if (!_store.TryGetValue(sessionToken, out SessionEntry? entry))
            {
                return ValueTask.FromResult(new SessionScope(null));
            }

            if (entry.Snapshot.ExpiresAtUnixMilliseconds <= Clock.UnixMillisecondsNow())
            {
                if (((ICollection<KeyValuePair<ulong, SessionEntry>>)_store).Remove(new KeyValuePair<ulong, SessionEntry>(sessionToken, entry)))
                {
                    _ = Interlocked.Increment(ref _totalExpired);
                    entry.Return();
                }

                return ValueTask.FromResult(new SessionScope(null));
            }

            if (predicate is not null && !predicate(entry))
            {
                return ValueTask.FromResult(new SessionScope(null));
            }

            if (((ICollection<KeyValuePair<ulong, SessionEntry>>)_store).Remove(new KeyValuePair<ulong, SessionEntry>(sessionToken, entry)))
            {
                _ = Interlocked.Increment(ref _totalConsumed);
                return ValueTask.FromResult(new SessionScope(entry));
            }

            return ValueTask.FromResult(new SessionScope(null));
        }
    }

    /// <inheritdoc />
    public string GenerateReport()
    {
        System.Text.StringBuilder sb = new();
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"InMemorySessionStore Status:");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Active Sessions : {_store.Count}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Stored    : {Volatile.Read(ref _totalStored)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Consumed  : {Volatile.Read(ref _totalConsumed)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Expired   : {Volatile.Read(ref _totalExpired)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Evicted   : {Volatile.Read(ref _totalEvicted)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Replaced  : {Volatile.Read(ref _totalReplaced)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Discarded : {Volatile.Read(ref _totalDiscarded)}");
        return sb.ToString();
    }

#if NET10_0_OR_GREATER
    /// <inheritdoc />
    public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        writer.WriteString("Type", "InMemorySessionStore");
        writer.WriteNumber("ActiveSessions", _store.Count);
        writer.WriteNumber("TotalStored", Volatile.Read(ref _totalStored));
        writer.WriteNumber("TotalConsumed", Volatile.Read(ref _totalConsumed));
        writer.WriteNumber("TotalExpired", Volatile.Read(ref _totalExpired));
        writer.WriteNumber("TotalEvicted", Volatile.Read(ref _totalEvicted));
        writer.WriteNumber("TotalReplaced", Volatile.Read(ref _totalReplaced));
        writer.WriteNumber("TotalDiscarded", Volatile.Read(ref _totalDiscarded));
        writer.WriteEndObject();
    }
#endif
}
