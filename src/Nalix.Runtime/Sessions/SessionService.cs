// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Tasks;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Internal;
using Nalix.Runtime.Options;

namespace Nalix.Runtime.Sessions;

/// <summary>
/// Coordinates session persistence by applying lifecycle policies and delegating to factory and storage.
/// </summary>
/// <remarks>
/// <para>The numbers of the report:</para>
/// <list type="bullet">
/// <item><description><c>MinAttributesForPersistence</c>: the configured <see cref="SessionStoreOptions.MinAttributesForPersistence"/>.</description></item>
/// <item><description><c>SessionTtl</c>: the configured <see cref="SessionStoreOptions.SessionTtl"/>.</description></item>
/// <item><description><c>TotalStoresAttempted</c>: calls of <see cref="SaveSessionAsync"/>.</description></item>
/// <item><description><c>TotalStoresSucceeded</c>: saves the store accepted.</description></item>
/// <item><description><c>TotalStoresFailed</c>: saves the store failed.</description></item>
/// <item><description><c>TotalStoresRejectedByPolicy</c>: saves not sent to the store: refused by the policy, or the connection was disposed or its session moved.</description></item>
/// <item><description><c>TotalConsumesAttempted</c>: resume requests, plus calls of <see cref="ConsumeAsync"/> made by the application.</description></item>
/// <item><description><c>TotalConsumesSucceeded</c>: resumes that restored the session, plus such calls that returned one.</description></item>
/// <item><description><c>TotalConsumesFailed</c>: every other resume request, plus such calls that returned none or threw.</description></item>
/// </list>
/// <para>
/// A resume request counts once, when it is decided, however often the store is read for it. Requests refused before
/// that (no service, already established, malformed, wrong stage, datagram session) and the library's own removal of
/// stored copies are not counted.
/// </para>
/// </remarks>
public sealed class SessionService : ISessionService, IDisposable, IReportable
{
    private readonly IWorkerHandle? _scavenger;

    private readonly ISessionStore _store;
    private readonly ISessionFactory _factory;
    private readonly ISessionPersistencePolicy _policy;
    private readonly SessionStoreOptions _options;

    private long _totalStoresAttempted;
    private long _totalStoresSucceeded;
    private long _totalStoresFailed;
    private long _totalStoresRejectedByPolicy;
    private long _totalConsumesAttempted;
    private long _totalConsumesSucceeded;
    private long _totalConsumesFailed;

    /// <summary>
    /// Coordinates session persistence by applying lifecycle policies and delegating to factory and storage.
    /// </summary>
    /// <param name="factory">The factory used to create session snapshots.</param>
    /// <param name="store">The underlying storage engine.</param>
    /// <param name="policy">The policy to determine if sessions should be persisted.</param>
    public SessionService(ISessionFactory? factory = null, ISessionStore? store = null, ISessionPersistencePolicy? policy = null)
    {
        _factory = factory ?? new SessionFactory();
        _store = store ?? new InMemorySessionStore();
        _policy = policy ?? InstanceManager.Instance.GetExistingInstance<ISessionPersistencePolicy>() ?? new DefaultSessionPersistencePolicy();
        _options = ConfigurationManager.Instance.Get<SessionStoreOptions>();

        if (_store is IWorker hostedWorker)
        {
            _scavenger = InstanceManager.Instance.GetOrCreateInstance<TaskManager>()
                                                 .ScheduleWorker(hostedWorker);
        }
    }

    /// <summary>
    /// Attempts to persist the session for the specified connection if it meets the required policies.
    /// </summary>
    /// <param name="connection">The connection to persist.</param>
    /// <param name="cancellationToken">A cancellation token for the operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the operation.</returns>
    public ValueTask SaveSessionAsync(IConnection connection, CancellationToken cancellationToken = default)
    {
        _ = Interlocked.Increment(ref _totalStoresAttempted);
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.IsDisposed)
        {
            _ = Interlocked.Increment(ref _totalStoresRejectedByPolicy);
            return ValueTask.CompletedTask;
        }

        // A session a resume moved away belongs to the other connection now.
        if ((connection.Attributes is not null && connection.GetRuntimeState().SessionOwner == SessionOwner.Moved) || !_policy.ShouldPersist(connection))
        {
            _ = Interlocked.Increment(ref _totalStoresRejectedByPolicy);
            return ValueTask.CompletedTask;
        }

        SessionEntry entry = _factory.CreateSession(connection);
        try
        {
            ValueTask task = _store.StoreAsync(entry, cancellationToken);
            if (task.IsCompletedSuccessfully)
            {
                _ = Interlocked.Increment(ref _totalStoresSucceeded);
                return task;
            }

            return AWAIT_STORE_ASYNC(this, task, entry);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            _ = Interlocked.Increment(ref _totalStoresFailed);
            entry.Return(); // Reclaim pooled resources on failure
            throw;
        }

        static async ValueTask AWAIT_STORE_ASYNC(SessionService self, ValueTask task, SessionEntry entry)
        {
            try
            {
                await task.ConfigureAwait(false);
                _ = Interlocked.Increment(ref self._totalStoresSucceeded);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                _ = Interlocked.Increment(ref self._totalStoresFailed);
                entry.Return(); // Reclaim pooled resources on failure
                throw;
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask<SessionScope> ConsumeAsync(ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
    {
        _ = Interlocked.Increment(ref _totalConsumesAttempted);
        try
        {
            ValueTask<SessionScope> task = _store.ConsumeAsync(sessionToken, predicate, cancellationToken);
            if (task.IsCompleted)
            {
                SessionScope scope = task.Result;
                if (scope.IsValid)
                {
                    _ = Interlocked.Increment(ref _totalConsumesSucceeded);
                }
                else
                {
                    _ = Interlocked.Increment(ref _totalConsumesFailed);
                }

                // The store's ValueTask has been consumed; it may be backed by a pooled source, so never hand it out again.
                return new ValueTask<SessionScope>(scope);
            }

            return AWAIT_CONSUME_ASYNC(this, task);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            _ = Interlocked.Increment(ref _totalConsumesFailed);
            throw;
        }

        static async ValueTask<SessionScope> AWAIT_CONSUME_ASYNC(SessionService self, ValueTask<SessionScope> task)
        {
            try
            {
                SessionScope scope = await task.ConfigureAwait(false);
                if (scope.IsValid)
                {
                    _ = Interlocked.Increment(ref self._totalConsumesSucceeded);
                }
                else
                {
                    _ = Interlocked.Increment(ref self._totalConsumesFailed);
                }
                return scope;
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                _ = Interlocked.Increment(ref self._totalConsumesFailed);
                throw;
            }
        }
    }

    /// <summary>
    /// Reads and removes a stored session for a resume request, without counting it: <see cref="CountResume"/> counts
    /// the request once it is decided.
    /// </summary>
    internal ValueTask<SessionScope> ReadForResumeAsync(ulong sessionToken, Func<SessionEntry, bool> predicate)
        => _store.ConsumeAsync(sessionToken, predicate);

    /// <summary>Counts one decided resume request.</summary>
    /// <param name="succeeded">Whether the session was restored on the new connection.</param>
    internal void CountResume(bool succeeded)
    {
        _ = Interlocked.Increment(ref _totalConsumesAttempted);
        _ = succeeded
            ? Interlocked.Increment(ref _totalConsumesSucceeded)
            : Interlocked.Increment(ref _totalConsumesFailed);
    }

    /// <summary>Removes a stored copy nobody may use any more, without counting it as a consume.</summary>
    internal ValueTask DiscardAsync(ulong sessionToken)
    {
        if (_store is InMemorySessionStore memory)
        {
            memory.Discard(sessionToken);
            return default;
        }

        return CONSUME_ASYNC(_store, sessionToken);

        // Any other store offers only the consume.
        static async ValueTask CONSUME_ASYNC(ISessionStore store, ulong token)
        {
            using SessionScope scope = await store.ConsumeAsync(token).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_scavenger is not null)
        {
            try
            {
                // TaskManager might already be disposing or the worker might be cancelled.
                // We call Dispose() which triggers the internal Cts.Cancel().
                _scavenger.Dispose();
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { /* Safety catch for disposal races */ }
        }
    }

    /// <inheritdoc />
    public string GenerateReport()
    {
        System.Text.StringBuilder sb = new();
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"SessionService Status:");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Min Attributes Policy   : {_options.MinAttributesForPersistence}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Session TTL             : {_options.SessionTtl}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Stores Attempted  : {Volatile.Read(ref _totalStoresAttempted)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Stores Succeeded  : {Volatile.Read(ref _totalStoresSucceeded)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Stores Failed     : {Volatile.Read(ref _totalStoresFailed)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Stores Rejected   : {Volatile.Read(ref _totalStoresRejectedByPolicy)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Consumes Attempted: {Volatile.Read(ref _totalConsumesAttempted)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Consumes Succeeded: {Volatile.Read(ref _totalConsumesSucceeded)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Total Consumes Failed   : {Volatile.Read(ref _totalConsumesFailed)}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Store Type              : {_store.GetType().FullName}");

        if (_store is IReportable storeReportable)
        {
            _ = sb.AppendLine();
            _ = sb.Append(storeReportable.GenerateReport());
        }

        return sb.ToString();
    }

#if NET10_0_OR_GREATER
    /// <inheritdoc />
    public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        writer.WriteString("Type", "SessionService");
        writer.WriteNumber("MinAttributesForPersistence", _options.MinAttributesForPersistence);
        writer.WriteString("SessionTtl", _options.SessionTtl.ToString());
        writer.WriteNumber("TotalStoresAttempted", Volatile.Read(ref _totalStoresAttempted));
        writer.WriteNumber("TotalStoresSucceeded", Volatile.Read(ref _totalStoresSucceeded));
        writer.WriteNumber("TotalStoresFailed", Volatile.Read(ref _totalStoresFailed));
        writer.WriteNumber("TotalStoresRejectedByPolicy", Volatile.Read(ref _totalStoresRejectedByPolicy));
        writer.WriteNumber("TotalConsumesAttempted", Volatile.Read(ref _totalConsumesAttempted));
        writer.WriteNumber("TotalConsumesSucceeded", Volatile.Read(ref _totalConsumesSucceeded));
        writer.WriteNumber("TotalConsumesFailed", Volatile.Read(ref _totalConsumesFailed));

        if (_store is IReportable storeReportable)
        {
            writer.WritePropertyName("Store");
            storeReportable.WriteReportData(writer);
        }
        else
        {
            writer.WriteString("StoreType", _store.GetType().FullName);
        }

        writer.WriteEndObject();
    }
#endif
}
