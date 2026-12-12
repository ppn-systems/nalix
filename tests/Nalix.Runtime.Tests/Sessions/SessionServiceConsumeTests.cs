// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using FluentAssertions;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Runtime.Sessions;
using Xunit;

namespace Nalix.Runtime.Tests.Sessions;

public sealed class SessionServiceConsumeTests
{
    /// <summary>
    /// A reusable completion source in the style of pooled sources: once its result has been read it is reset
    /// for the next operation, so the token of the previous operation is no longer valid.
    /// </summary>
    private sealed class PooledScopeSource : IValueTaskSource<SessionScope>
    {
        private ManualResetValueTaskSourceCore<SessionScope> _core;

        public int GetResultCalls { get; private set; }

        public ValueTask<SessionScope> Complete(SessionScope result)
        {
            _core.SetResult(result);
            return new ValueTask<SessionScope>(this, _core.Version);
        }

        public SessionScope GetResult(short token)
        {
            GetResultCalls++;
            SessionScope result = _core.GetResult(token);
            _core.Reset();
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class PooledSourceStore(SessionEntry? entry) : ISessionStore
    {
        public PooledScopeSource Source { get; } = new();

        public ValueTask StoreAsync(SessionEntry entry, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<SessionScope> ConsumeAsync(ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
            => this.Source.Complete(new SessionScope(entry));
    }

    [Fact]
    public async Task ConsumeAsync_StoreCompletesSynchronouslyFromPooledSource_ReadsResultOnce()
    {
        SessionEntry entry = new(new SessionSnapshot { SessionToken = 7, ExpiresAtUnixMilliseconds = long.MaxValue }, 1);
        PooledSourceStore store = new(entry);
        SessionService service = new(store: store);

        using SessionScope scope = await service.ConsumeAsync(7);

        scope.Value.Should().BeSameAs(entry);
        store.Source.GetResultCalls.Should().Be(1);
        string report = service.GenerateReport();
        report.Should().Contain("Total Consumes Succeeded: 1");
        report.Should().Contain("Total Consumes Failed   : 0");
    }

    [Fact]
    public async Task ConsumeAsync_StoreCompletesSynchronouslyFromPooledSourceWithoutEntry_ReadsResultOnce()
    {
        PooledSourceStore store = new(null);
        SessionService service = new(store: store);

        using SessionScope scope = await service.ConsumeAsync(7);

        scope.IsValid.Should().BeFalse();
        store.Source.GetResultCalls.Should().Be(1);
        string report = service.GenerateReport();
        report.Should().Contain("Total Consumes Succeeded: 0");
        report.Should().Contain("Total Consumes Failed   : 1");
    }
}
