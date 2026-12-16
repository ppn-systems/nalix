// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions.Diagnostics;
using Nalix.Hosting.Internal;
using Xunit;
using CodecEvents = Nalix.Codec.DiagnosticsEvents;
using EnvironmentEvents = Nalix.Environment.DiagnosticsEvents;

namespace Nalix.Hosting.Tests.Internal;

public sealed class DiagnosticChannelTests
{
    [Fact]
    public void OnNext_WithManualOverrideOverwrittenEvent_LogsWarning()
    {
        CapturingLogger logger = new(LogLevel.Information);
        using DiagnosticChannel channel = new(logger);
        IObserver<KeyValuePair<string, object?>> observer = channel;

        observer.OnNext(new KeyValuePair<string, object?>(
            EnvironmentEvents.Configuration.ManualOverrideOverwritten,
            new DiagnosticLog("Test", "manual-override-overwritten type=SampleOptions")));

        (LogLevel level, string message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("manual-override-overwritten", message, StringComparison.Ordinal);
    }

    [Fact]
    public void OnNext_WithStringPayload_LogsTheString()
    {
        CapturingLogger logger = new(LogLevel.Trace);
        using DiagnosticChannel channel = new(logger);
        IObserver<KeyValuePair<string, object?>> observer = channel;

        observer.OnNext(new KeyValuePair<string, object?>(CodecEvents.Packet.Malformed, "Sample.Packets.LoginPacket"));

        (LogLevel level, string message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Trace, level);
        Assert.Equal("[Packet.Malformed] Sample.Packets.LoginPacket", message);
    }

    [Fact]
    public void OnNext_WithPayloadThatHasAnIndexer_LogsItsOtherProperties()
    {
        CapturingLogger logger = new(LogLevel.Trace);
        using DiagnosticChannel channel = new(logger);
        IObserver<KeyValuePair<string, object?>> observer = channel;

        observer.OnNext(new KeyValuePair<string, object?>(CodecEvents.Packet.Malformed, new IndexedPayload()));

        (_, string message) = Assert.Single(logger.Entries);
        Assert.Equal("[Packet.Malformed] dropped [Count=3]", message);
    }

    private sealed class IndexedPayload
    {
        public string Message => "dropped";

        public int Count => 3;

        public int this[int index] => index;
    }

    private sealed class CapturingLogger(LogLevel minimumLevel) : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (this.IsEnabled(logLevel))
            {
                this.Entries.Enqueue((logLevel, formatter(state, exception)));
            }
        }
    }
}
