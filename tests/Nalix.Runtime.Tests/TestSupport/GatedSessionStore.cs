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

    public ValueTask<SessionScope> ConsumeAsync(
        ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
    {
        Action? before = this.BeforeConsume;
        this.BeforeConsume = null;
        before?.Invoke();

        return _inner.ConsumeAsync(sessionToken, predicate, cancellationToken);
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
