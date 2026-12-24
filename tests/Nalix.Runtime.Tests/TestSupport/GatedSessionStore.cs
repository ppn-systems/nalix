// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Runtime.Sessions;

namespace Nalix.Runtime.Tests.TestSupport;

/// <summary>A store whose saves can be held, so that an entry becomes visible only when the test lets it.</summary>
internal sealed class GatedSessionStore : ISessionStore
{
    private readonly InMemorySessionStore _inner = new();
    private readonly List<TaskCompletionSource> _held = [];

    public bool HoldSaves { get; set; }

    /// <summary>Names the request a read belongs to; it flows with the caller's execution context.</summary>
    public static AsyncLocal<string?> Caller { get; } = new();

    /// <summary>Awaited before a read with a predicate runs.</summary>
    public Func<string?, Task>? BeforeRead { get; set; }

    /// <summary>Awaited after a read with a predicate ran, before it answers.</summary>
    public Func<string?, Task>? AfterRead { get; set; }

    /// <summary>Fails every consume without a predicate, which is how a stored copy is removed.</summary>
    public bool FailRemovals { get; set; }

    /// <summary>Fails every save.</summary>
    public bool FailSaves { get; set; }

    /// <summary>Runs once, before the next consume.</summary>
    public Action? BeforeConsume { get; set; }

    public async ValueTask StoreAsync(SessionEntry entry, CancellationToken cancellationToken = default)
    {
        if (this.HoldSaves)
        {
            TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_held)
            {
                _held.Add(gate);
            }

            await gate.Task.ConfigureAwait(false);
        }

        if (this.FailSaves)
        {
            throw new IOException("store down");
        }

        await _inner.StoreAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<SessionScope> ConsumeAsync(
        ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
    {
        Action? before = this.BeforeConsume;
        this.BeforeConsume = null;
        before?.Invoke();

        if (predicate is null && this.FailRemovals)
        {
            throw new IOException("store down");
        }

        if (predicate is not null && this.BeforeRead is { } beforeRead)
        {
            await beforeRead(Caller.Value).ConfigureAwait(false);
        }

        SessionScope scope = await _inner.ConsumeAsync(sessionToken, predicate, cancellationToken).ConfigureAwait(false);

        if (predicate is not null && this.AfterRead is { } afterRead)
        {
            await afterRead(Caller.Value).ConfigureAwait(false);
        }

        return scope;
    }

    /// <summary>Completes every held save and lets the following ones through.</summary>
    public void Release()
    {
        this.HoldSaves = false;
        lock (_held)
        {
            foreach (TaskCompletionSource gate in _held)
            {
                _ = gate.TrySetResult();
            }

            _held.Clear();
        }
    }

    /// <summary>Tells whether an entry is stored under the token, leaving it there.</summary>
    public async Task<bool> ContainsAsync(ulong sessionToken)
    {
        bool found = false;
        using SessionScope scope = await _inner.ConsumeAsync(sessionToken, _ =>
        {
            found = true;
            return false;
        }).ConfigureAwait(false);

        return found;
    }
}
