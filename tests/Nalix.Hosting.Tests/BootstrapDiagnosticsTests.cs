// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Memory;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;
using FrameworkEvents = Nalix.Framework.DiagnosticsEvents;

namespace Nalix.Hosting.Tests;

/// <summary>
/// Verifies <see cref="Bootstrap.ForwardDiagnostics(ILogger)"/> and the errors of Hosting that are diagnostic events.
/// </summary>
[Collection(TestCollections.Diagnostics)]
public sealed class BootstrapDiagnosticsTests : IDisposable
{
    public void Dispose()
    {
        Bootstrap.DiagnosticChannel?.Dispose();
        Bootstrap.DiagnosticChannel = null;
        TestInstances.Clear();
    }

    [Fact]
    public void ForwardDiagnostics_WhenAWarningIsWritten_GivesTheStateTagAndMessageUntilDisposed()
    {
        CapturingLogger logger = new();
        IDisposable forwarding = Bootstrap.ForwardDiagnostics(logger);

        Write("forwarded n=1");
        forwarding.Dispose();
        Write("forwarded n=2");

        Entry entry = Assert.Single(logger.Entries);
        Assert.Equal("Test", entry.State["Tag"]);
        Assert.Equal("forwarded n=1", entry.State["Message"]);
    }

    [Fact]
    public void ForwardDiagnostics_WithTheLoggerOfUseLogger_GivesItEveryEventTwice()
    {
        CapturingLogger logger = new();
        _ = NetworkApplication.CreateBuilder().UseLogger(logger);
        using IDisposable forwarding = Bootstrap.ForwardDiagnostics(logger);

        Write("twice n=1");

        Assert.Equal(2, logger.Entries.Count);
    }

    [Fact]
    public void ForwardDiagnostics_WhenTheLoggerIsNull_ThrowsArgumentNullException()
        => Assert.Throws<ArgumentNullException>(static () => Bootstrap.ForwardDiagnostics(null!));

    [Fact]
    public void ProcessFrame_WhenAnExceptionLeavesTheProtocol_ReachesEveryReceiverWithTheSameLine()
    {
        CapturingLogger used = new();
        CapturingLogger forwarded = new();
        CapturingLogger constructed = new();
        _ = NetworkApplication.CreateBuilder().UseLogger(used);
        using IDisposable forwarding = Bootstrap.ForwardDiagnostics(forwarded);
        InvalidOperationException failure = new("boom");
        IProtocol protocol = Substitute.For<IProtocol>();
        protocol.When(static p => p.ProcessMessage(Arg.Any<object?>(), Arg.Any<IConnectionEventArgs>())).Do(_ => throw failure);

        ProcessOneFrame(new DefaultFrameProcessor(constructed, protocol));

        foreach (CapturingLogger logger in new[] { used, forwarded })
        {
            Entry entry = Assert.Single(logger.Entries, static e => e.Level == LogLevel.Error);
            Assert.Equal("[NW.DefaultFrameProcessor:ProcessFrame] Unhandled exception during message processing.", entry.Text);
            Assert.Same(failure, entry.Exception);
        }

        Assert.DoesNotContain(constructed.Entries, static e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void UnobservedTaskException_WhenReported_ReachesEveryReceiverWithTheSameLine()
    {
        CapturingLogger used = new();
        CapturingLogger forwarded = new();
        _ = NetworkApplication.CreateBuilder().UseLogger(used);
        using IDisposable forwarding = Bootstrap.ForwardDiagnostics(forwarded);
        AggregateException failure = new("boom");

        Bootstrap.REPORT_UNOBSERVED_TASK_EXCEPTION(failure);

        foreach (CapturingLogger logger in new[] { used, forwarded })
        {
            Entry entry = Assert.Single(logger.Entries, static e => e.Level == LogLevel.Error);
            Assert.Equal("[BOOTSTRAP] Unobserved task exception occurred.", entry.Text);
            Assert.Same(failure, entry.Exception);
        }
    }

    private static void Write(string message)
        => FrameworkEvents.Write(FrameworkEvents.Tasks.Failed, new DiagnosticLog("Test", message));

    // The shared pool manager is set once per process and other tests clear InstanceManager, so take the one in
    // place and register it again when it is gone.
    private static void EnsurePools()
    {
        try
        {
            ObjectPoolManager.Configure(new ObjectPoolManager());
        }
        catch (InvalidOperationException)
        {
            // Already configured by another test of this process.
        }

        if (InstanceManager.Instance.GetExistingInstance<IObjectPoolManager>() is null)
        {
            InstanceManager.Instance.Register<IObjectPoolManager>(ObjectPoolManager.Shared);
            InstanceManager.Instance.Register(ObjectPoolManager.Shared);
        }
    }

    private static void ProcessOneFrame(DefaultFrameProcessor processor)
    {
        EnsurePools();

        using System.Net.Sockets.Socket socket = new(
            System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        using Connection connection = new(socket, Substitute.For<IOpCodeExtractor>(), new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 1));
        ConnectionEventArgs args = (ConnectionEventArgs)typeof(Connection)
            .GetMethod("AcquireEventArgs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(connection, null)!;
        _ = typeof(ConnectionEventArgs)
            .GetMethod("Initialize", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                [typeof(IBufferLease), typeof(IConnection)])!
            .Invoke(args, [BufferLease.CopyFrom(new byte[16]), connection]);
        try
        {
            processor.ProcessFrame(null, args);
        }
        finally
        {
            args.Dispose();
        }
    }

    private sealed record Entry(LogLevel Level, string Text, Exception? Exception, Dictionary<string, object?> State);

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<Entry> _entries = new();

        public IReadOnlyList<Entry> Entries => [.. _entries.Where(static e => e.Level >= LogLevel.Warning)];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue(new Entry(
                logLevel,
                formatter(state, exception),
                exception,
                ((IReadOnlyList<KeyValuePair<string, object?>>)state!).ToDictionary(static p => p.Key, static p => p.Value)));
    }
}
