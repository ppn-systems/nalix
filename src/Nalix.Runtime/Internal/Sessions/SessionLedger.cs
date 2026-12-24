// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Options;
using Nalix.Runtime.Sessions;

namespace Nalix.Runtime.Internal.Sessions;

/// <summary>
/// Keeps, per session token, the connection of this process a session was saved for and the saves still in flight.
/// </summary>
/// <remarks>
/// <para>
/// A stored session is only as new as its last save. While an entry exists, a resume can continue from the
/// connection itself, or wait for the save made as it closes, instead of an older stored copy.
/// </para>
/// <para>
/// An entry is removed once its connection has closed and no save is in flight. The one exception is a token whose
/// stored copy could not be removed: its entry is kept until that copy has expired, up to a fixed number of entries.
/// </para>
/// </remarks>
internal static class SessionLedger
{
    private const int SweepInterval = 1024;

    private static readonly ConcurrentDictionary<ulong, Entry> s_entries = new();
    private static int s_additions;
    private static int s_kept;

    /// <summary>The longest a resume waits for a save in flight.</summary>
    private static readonly TimeSpan s_saveWait = TimeSpan.FromSeconds(2);

    /// <summary>Gets the number of entries.</summary>
    internal static int Count => s_entries.Count;

    /// <summary>Gets the number of entries kept past the close of their connection.</summary>
    internal static int KeptCount => Volatile.Read(ref s_kept);

    /// <summary>
    /// Gets or sets how many entries may be kept past the close of their connection. Entries of live connections do
    /// not count.
    /// </summary>
    internal static int KeptLimit { get; set; } = InMemorySessionStore.DefaultMaxSessions;

    /// <summary>Gets the entry of a token, or <see langword="null"/> when this process has none.</summary>
    internal static Entry? Find(ulong sessionToken) => s_entries.TryGetValue(sessionToken, out Entry? entry) ? entry : null;

    /// <summary>Gets or adds the entry of a connection's own session.</summary>
    internal static Entry GetOrAdd(IConnection connection, ISessionService service)
    {
        ulong token = connection.ConnectionId;
        Entry? created = null;
        while (true)
        {
            if (!s_entries.TryGetValue(token, out Entry? existing))
            {
                created ??= new(token, connection, connection.GetRuntimeState(), service);
                if (!s_entries.TryAdd(token, created))
                {
                    continue;
                }
            }
            else if (existing.Connection is null || ReferenceEquals(existing.Connection, connection))
            {
                return existing;
            }
            else
            {
                // Another connection object under the same identifier: what is known belongs to the earlier one.
                created ??= new(token, connection, connection.GetRuntimeState(), service);
                if (!s_entries.TryUpdate(token, created, existing))
                {
                    continue;
                }

                existing.ReleaseKept();
            }

            break;
        }

        connection.ConnectionClosed += created.OnConnectionClosed;
        if (Interlocked.Increment(ref s_additions) % SweepInterval == 0)
        {
            SWEEP();
        }

        return created;

        // A connection whose close was already being signaled when it was added never raises the event for us.
        static void SWEEP()
        {
            foreach (KeyValuePair<ulong, Entry> pair in s_entries)
            {
                pair.Value.Sweep();
            }
        }
    }

    /// <summary>
    /// Saves the session of a live connection and keeps track of the save. Nothing is saved once the session was
    /// claimed by a resume or by the close of the connection.
    /// </summary>
    internal static ValueTask SaveAsync(ISessionService service, IConnection connection)
    {
        // Datagram sessions are never resumed, and a disposed connection is rejected by the service itself.
        if (connection.IsDisposed || connection.Attributes is null || connection.IsDatagramSession())
        {
            return service.SaveSessionAsync(connection);
        }

        Entry entry = GetOrAdd(connection, service);
        if (!entry.TryBeginSave())
        {
            return default;
        }

        ValueTask save;
        try
        {
            save = service.SaveSessionAsync(connection);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            _ = entry.EndSaveAsync().AsTask();
            throw;
        }

        return save.IsCompletedSuccessfully ? entry.EndSaveAsync() : AWAIT_SAVE_ASYNC(save, entry);

        static async ValueTask AWAIT_SAVE_ASYNC(ValueTask save, Entry entry)
        {
            try
            {
                await save.ConfigureAwait(false);
            }
            finally
            {
                await entry.EndSaveAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The state of a connection that a resume carries over.</summary>
    internal sealed record LiveState(
        uint SendSequence, uint ReceiveSequence, PermissionLevel Level, string? UserId,
        List<KeyValuePair<AttributeKey, object>> Attributes)
    {
        /// <summary>Reads the current state of a connection.</summary>
        internal static LiveState Capture(IConnection connection)
        {
            uint send = connection.Transport.SendSequence.Current();
            uint receive = connection.Transport.ReceiveSequence.Current();

            List<KeyValuePair<AttributeKey, object>> attributes = [];
            foreach (KeyValuePair<AttributeKey, object> attribute in connection.Attributes)
            {
                if (attribute.Key != ConnectionAttributes.SequenceState &&
                    attribute.Key != ConnectionAttributes.RuntimeState &&
                    attribute.Key != ConnectionAttributes.OwnerHub)
                {
                    attributes.Add(attribute);
                }
            }

            return new LiveState(send, receive, connection.Level, connection.UserId, attributes);
        }
    }

    /// <summary>What this process knows about one session token.</summary>
    internal sealed class Entry(ulong token, IConnection connection, RuntimeConnectionState state, ISessionService service)
    {
        private readonly Lock _gate = new();
        private int _saves;
        private int _reads;
        private TaskCompletionSource? _readsDone;
        private TaskCompletionSource? _savesDone;
        private TaskCompletionSource? _finalDone;
        private bool _stored;
        private bool _closed;
        private bool _used;
        private bool _retired;
        private bool _finalStored;
        private long _keepUntil;
        private bool _kept;
        private int _version;
        private Bytes32 _closingSecret;
        private CipherSuiteType _closingAlgorithm;

        /// <summary>Gets the connection, until it has closed.</summary>
        internal IConnection? Connection { get; private set; } = connection;

        /// <summary>Gets the runtime state of the connection, which holds the claim on its session.</summary>
        internal RuntimeConnectionState State { get; } = state;

        /// <summary>Gets the state of a connection moved to another one, as it was when it closed.</summary>
        internal LiveState? StateAtClose { get; private set; }

        /// <summary>Gets a value indicating whether a resume with a valid proof already used the token.</summary>
        internal bool IsUsed
        {
            get
            {
                lock (_gate)
                {
                    return _used;
                }
            }
        }

        /// <summary>
        /// Registers a read of the stored copy, so that the final save does not replace it until the read ends.
        /// </summary>
        /// <param name="isFinal">Whether the stored copy is the one saved as the connection closed.</param>
        /// <returns><see langword="false"/> while a final save is in flight.</returns>
        internal bool TryBeginRead(out bool isFinal)
        {
            lock (_gate)
            {
                isFinal = _finalStored;
                if (_finalDone is not null)
                {
                    return false;
                }

                _reads++;
                return true;
            }
        }

        /// <summary>Ends a read registered by <see cref="TryBeginRead"/>.</summary>
        internal void EndRead()
        {
            lock (_gate)
            {
                if (--_reads == 0)
                {
                    _ = _readsDone?.TrySetResult();
                    _readsDone = null;
                }
            }
        }

        /// <summary>Gets a number that changes whenever a save of this session completes.</summary>
        internal int Version
        {
            get
            {
                lock (_gate)
                {
                    return _version;
                }
            }
        }

        /// <summary>
        /// Marks the token used when the proof matches the key this process holds for the session, for a resume that
        /// cannot wait for the stored copy to check it against. Check and mark are one step, so the entry, which holds
        /// the key, cannot go away between them.
        /// </summary>
        /// <returns><see langword="true"/> when this call marked the token.</returns>
        internal bool TryUseIfProvenBy(Bytes32 proof)
        {
            lock (_gate)
            {
                SessionSnapshot key;
                if (_finalDone is not null)
                {
                    key = new SessionSnapshot { Secret = _closingSecret, Algorithm = _closingAlgorithm };
                }
                else if (this.Connection is { IsDisposed: false } live)
                {
                    key = new SessionSnapshot { Secret = live.Secret, Algorithm = live.Algorithm };
                }
                else
                {
                    return false;
                }

                return SessionResumeProof.IsRequestValid(key, token, proof) && this.TryUse();
            }
        }

        /// <summary>Marks the token used. Only the first caller succeeds.</summary>
        internal bool TryUse()
        {
            lock (_gate)
            {
                if (_used)
                {
                    return false;
                }

                _used = true;
                return true;
            }
        }

        /// <summary>Claims the session for a resume, and returns who holds it now.</summary>
        internal SessionOwner ClaimMoved()
        {
            lock (_gate)
            {
                _ = this.State.TryClaimSession(SessionOwner.Moved);
                return this.State.SessionOwner;
            }
        }

        /// <summary>
        /// Waits, for a bounded time, until no save of this session is in flight.
        /// </summary>
        /// <returns><see langword="false"/> when the time ran out.</returns>
        internal async ValueTask<bool> WaitForSavesAsync()
        {
            Task pending;
            lock (_gate)
            {
                // The final save starts after the earlier ones, so it covers them.
                if (_finalDone is not null)
                {
                    pending = _finalDone.Task;
                }
                else if (_saves > 0)
                {
                    pending = this.SavesDone();
                }
                else
                {
                    return true;
                }
            }

            try
            {
                await pending.WaitAsync(s_saveWait).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        /// <summary>
        /// Ends the use of the token: whatever a save completed since <paramref name="consumedVersion"/> stored under
        /// it is removed, as is whatever a save still in flight stores later.
        /// </summary>
        internal async ValueTask RetireAsync(int consumedVersion)
        {
            bool changed;
            lock (_gate)
            {
                _used = true;
                _retired = true;
                changed = _version != consumedVersion;
            }

            if (changed)
            {
                _ = await this.DropStoredAsync().ConfigureAwait(false);
            }

            this.TryRemove();
        }

        internal bool TryBeginSave()
        {
            lock (_gate)
            {
                if (this.State.SessionOwner != SessionOwner.Connection)
                {
                    return false;
                }

                _saves++;
                return true;
            }
        }

        internal ValueTask EndSaveAsync()
        {
            bool retired;
            lock (_gate)
            {
                _stored = true;
                _version++;
                retired = _retired;
                if (--_saves == 0)
                {
                    _ = _savesDone?.TrySetResult();
                    _savesDone = null;
                }
            }

            if (retired)
            {
                return DROP_ASYNC(this);
            }

            this.TryRemove();
            return default;

            static async ValueTask DROP_ASYNC(Entry self) => _ = await self.DropStoredAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Claims the session for the final save of a closing connection.
        /// </summary>
        /// <returns><see langword="false"/> when the session was moved, so there is nothing to save.</returns>
        internal bool TryBeginFinalSave()
        {
            lock (_gate)
            {
                if (!this.State.TryClaimSession(SessionOwner.Closing))
                {
                    return false;
                }

                if (this.Connection is { } closing)
                {
                    _closingSecret = closing.Secret;
                    _closingAlgorithm = closing.Algorithm;
                }

                _finalDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return true;
            }
        }

        /// <summary>
        /// Saves the snapshot of the closing connection in place of the older stored copy, then disposes it.
        /// </summary>
        internal async Task SaveFinalAsync(ISessionService finalService, IConnection? snapshot)
        {
            try
            {
                Task saves;
                Task reads;
                lock (_gate)
                {
                    saves = _saves > 0 ? this.SavesDone() : Task.CompletedTask;
                    reads = _reads > 0
                        ? (_readsDone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                        : Task.CompletedTask;
                }

                // An earlier save that completed after the final one would put older state back, and a resume reading
                // the older copy must not find the final one removed or half replaced.
                await saves.ConfigureAwait(false);
                await reads.ConfigureAwait(false);

                bool stored;
                lock (_gate)
                {
                    stored = _stored;
                }

                // The older copy goes first: when the final save stores nothing, nothing is left to resume from.
                if ((!stored || await this.DropStoredAsync().ConfigureAwait(false)) && snapshot is not null)
                {
                    await finalService.SaveSessionAsync(snapshot).ConfigureAwait(false);
                    lock (_gate)
                    {
                        _stored = true;
                        _finalStored = true;
                        _version++;
                    }
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // Background persistence failures are ignored in fire-and-forget scenarios
            }
            finally
            {
                snapshot?.Dispose();

                bool retired;
                lock (_gate)
                {
                    retired = _retired;
                }

                if (retired)
                {
                    _ = await this.DropStoredAsync().ConfigureAwait(false);
                }

                lock (_gate)
                {
                    this.Connection = null;
                    _closed = true;
                    _closingSecret = Bytes32.Zero;
                    _finalDone!.SetResult();
                    _finalDone = null;
                }

                this.TryRemove();
            }
        }

        internal void OnConnectionClosed(object? _, IConnectionEventArgs args) => this.Close(args.Connection);

        internal void Sweep()
        {
            IConnection? connection;
            lock (_gate)
            {
                connection = _finalDone is null ? this.Connection : null;
            }

            if (connection is { IsDisposed: true })
            {
                this.Close(connection);
            }
            else
            {
                this.TryRemove();
            }
        }

        private void Close(IConnection connection)
        {
            bool abandoned;
            bool stored;
            lock (_gate)
            {
                stored = _stored;

                // Nothing claimed the session while the connection closed: there is no final save coming.
                abandoned = this.State.TryClaimSession(SessionOwner.Closed);
                if (abandoned)
                {
                    _retired = true;
                }
                else if (this.State.SessionOwner == SessionOwner.Moved)
                {
                    try
                    {
                        this.StateAtClose = LiveState.Capture(connection);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The resume that claimed it refuses when it cannot read the connection either.
                    }
                }

                this.Connection = null;
                _closed = true;
            }

            if (abandoned && stored)
            {
                _ = this.DropStoredAsync().AsTask();
                return;
            }

            this.TryRemove();
        }

        private Task SavesDone()
            => (_savesDone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        private async ValueTask<bool> DropStoredAsync()
        {
            bool dropped = true;
            try
            {
                // The library's own clean-up is not a resume, so the service's own counters leave it out.
                if (service is SessionService own)
                {
                    await own.DiscardAsync(token).ConfigureAwait(false);
                }
                else
                {
                    using SessionScope scope = await service.ConsumeAsync(token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // The older copy may still be stored.
                dropped = false;
                this.Keep();
            }

            this.TryRemove();
            return dropped;
        }

        /// <summary>
        /// Keeps refusing the token until a stored copy of it has expired, putting the entry back when it has already
        /// left the ledger. Nothing is kept beyond <see cref="KeptLimit"/>.
        /// </summary>
        private void Keep()
        {
            long ttl = (long)ConfigurationManager.Instance.Get<SessionStoreOptions>().SessionTtl.TotalMilliseconds;
            Entry current;
            lock (_gate)
            {
                _used = true;
                _retired = true;

                if (!_kept)
                {
                    if (Interlocked.Increment(ref s_kept) > KeptLimit)
                    {
                        _ = Interlocked.Decrement(ref s_kept);
                        return;
                    }

                    _kept = true;
                }

                _keepUntil = System.Environment.TickCount64 + ttl;
                current = s_entries.GetOrAdd(token, this);
            }

            if (!ReferenceEquals(current, this))
            {
                // Another entry took the token's place: it does the refusing.
                this.ReleaseKept();
                current.Keep();
            }
        }

        internal void ReleaseKept()
        {
            lock (_gate)
            {
                if (_kept)
                {
                    _kept = false;
                    _ = Interlocked.Decrement(ref s_kept);
                }
            }
        }

        private void TryRemove()
        {
            lock (_gate)
            {
                // A used token is kept until the resume using it has retired it.
                if (!_closed || _saves > 0 || _finalDone is not null || (_used && !_retired) || System.Environment.TickCount64 < _keepUntil)
                {
                    return;
                }

                // Removed under the lock, so that an entry being kept at the same time is not dropped after all.
                if (s_entries.TryRemove(new KeyValuePair<ulong, Entry>(token, this)))
                {
                    this.ReleaseKept();
                }
            }
        }
    }
}
