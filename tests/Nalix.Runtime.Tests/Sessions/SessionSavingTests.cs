// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Sessions;

[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SessionSavingTests
{
    // Diagnostics are process-wide: run exclusively, and listen for this test's own source tag only.
    private readonly string _source = $"SessionSavingTests:{Guid.NewGuid():N}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveIgnoringFailureAsync_WhenStoreFails_ReportsTheFailureWithoutThrowing(bool throwsSynchronously)
    {
        IOException failure = new("store down");
        ISessionService service = Substitute.For<ISessionService>();
        _ = service.SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>())
            .Returns(_ => throwsSynchronously ? throw failure : ValueTask.FromException(failure));
        ConcurrentQueue<DiagnosticLog> logs = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new LogObserver(_source, logs));
        using FakeConnection connection = new();

        await SessionSaving.SaveIgnoringFailureAsync(service, connection, _source);

        DiagnosticLog log = Assert.Single(logs);
        Assert.Equal("session-save-failed", log.Message);
        Assert.Same(failure, log.Exception);
    }

    [Fact]
    public async Task SaveIgnoringFailureAsync_WhenSaveIsPending_CompletesOnlyAfterTheSave()
    {
        TaskCompletionSource pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISessionService service = Substitute.For<ISessionService>();
        _ = service.SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(pending.Task));
        ConcurrentQueue<DiagnosticLog> logs = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new LogObserver(_source, logs));
        using FakeConnection connection = new();

        Task save = SessionSaving.SaveIgnoringFailureAsync(service, connection, _source).AsTask();
        bool completedBeforeTheStore = save.IsCompleted;
        pending.SetResult();
        await save.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(completedBeforeTheStore);
        Assert.Empty(logs);
    }

    private sealed class LogObserver(string source, ConcurrentQueue<DiagnosticLog> logs) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog log && log.Tag == source)
            {
                logs.Enqueue(log);
            }
        }
    }
}
