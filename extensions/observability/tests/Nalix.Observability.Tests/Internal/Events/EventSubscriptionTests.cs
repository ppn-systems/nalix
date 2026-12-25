// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions.Diagnostics;
using Nalix.Environment.Memory;
using Nalix.Hosting;
using Nalix.Observability.Contracts;
using Nalix.Observability.Internal;
using Nalix.Observability.Internal.Events;
using Nalix.Observability.Tests.TestSupport;
using RuntimeEvents = Nalix.Runtime.DiagnosticsEvents;

namespace Nalix.Observability.Tests.Internal.Events;

/// <summary>
/// Verifies the events that reach the memory of the process through the diagnostic listeners, and the section
/// written from it.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class EventSubscriptionTests : IDisposable
{
    private const System.Reflection.BindingFlags NonPublicStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    public EventSubscriptionTests() => EventSubscription.Stop();

    public void Dispose()
    {
        EventSubscription.Stop();

        // The channel a test made with UseLogger.
        System.Reflection.FieldInfo channel = typeof(Bootstrap).GetField("DiagnosticChannel", NonPublicStatic)!;
        ((IDisposable?)channel.GetValue(null))?.Dispose();
        channel.SetValue(null, null);
    }

    [Fact]
    public void HistoryTargets_ByDefault_RecordTheEvents()
        => Assert.True(new ObservabilityOptions().HistoryTargets.HasFlag(RuntimeObservationTargets.EVENTS));

    [Fact]
    public void Write_AfterTheErrorsOfHosting_KeepsBoth()
    {
        EventSubscription.Start();
        InvalidOperationException failure = new("boom");

        _ = typeof(Bootstrap).GetMethod("REPORT_UNOBSERVED_TASK_EXCEPTION", NonPublicStatic)!.Invoke(null, [failure]);
        _ = typeof(Nalix.Hosting.Protocols.DefaultFrameProcessor).GetMethod("REPORT_UNHANDLED", NonPublicStatic)!.Invoke(null, [failure]);

        Assert.Equal(
            ["NW.DefaultFrameProcessor:ProcessFrame|Unhandled exception during message processing.", "BOOTSTRAP|Unobserved task exception occurred."],
            Read().GetProperty("Recent").EnumerateArray().Select(static e => $"{e.GetProperty("Source")}|{e.GetProperty("Message")}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UseObservability_TogetherWithUseLogger_GivesBothEveryEventOnce(bool loggerFirst)
    {
        CountingLogger logger = new();
        INetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        if (loggerFirst)
        {
            _ = builder.UseLogger(logger);
        }

        Use(builder, events: true);
        if (!loggerFirst)
        {
            _ = builder.UseLogger(logger);
        }

        Write(RuntimeEvents.Internal.Error, "both-get-it n=1");

        Assert.Equal(1, logger.Count);
        Assert.Equal(1, Read().GetProperty("Errors").GetInt64());
    }

    [Fact]
    public void UseObservability_WithoutUseLogger_KeepsEveryEventOnceAcrossASecondCall()
    {
        Use(NetworkApplication.CreateBuilder(), events: true);
        Write(RuntimeEvents.Internal.Warning, "first n=1");

        Use(NetworkApplication.CreateBuilder(), events: true);
        Write(RuntimeEvents.Internal.Warning, "first n=2");
        Write(RuntimeEvents.Internal.Information, "not-kept n=3");

        JsonElement events = Read();
        Assert.Equal(2, events.GetProperty("Warnings").GetInt64());
        Assert.Equal(2, Assert.Single(events.GetProperty("Groups").EnumerateArray()).GetProperty("Count").GetInt64());
    }

    [Fact]
    public void UseObservability_WithEventsDisabled_EndsTheSubscriptionAndWritesNoSection()
    {
        (DiagnosticListener Source, string Event)[] modules =
        [
            (Nalix.Codec.DiagnosticsEvents.Source, Nalix.Codec.DiagnosticsEvents.Serialization.Failure),
            (Nalix.Environment.DiagnosticsEvents.Source, Nalix.Environment.DiagnosticsEvents.Random.Failure),
            (Nalix.Framework.DiagnosticsEvents.Source, Nalix.Framework.DiagnosticsEvents.Tasks.Failed),
            (Nalix.Network.DiagnosticsEvents.Source, Nalix.Network.DiagnosticsEvents.Internal.Error),
            (RuntimeEvents.Source, RuntimeEvents.Internal.Error),
        ];
        Use(NetworkApplication.CreateBuilder(), events: true);
        Assert.All(modules, static m => Assert.True(m.Source.IsEnabled(m.Event)));

        Use(NetworkApplication.CreateBuilder(), events: false);

        Assert.All(modules, static m => Assert.False(m.Source.IsEnabled(m.Event)));
        using BufferLease lease = ObservationWriter.Write(RuntimeObservationTargets.EVENTS, out RuntimeObservationTargets written);
        Assert.Equal(RuntimeObservationTargets.NONE, written);
    }

    [Fact]
    public void Write_WhenAnEventIsKept_WritesTheSectionWithHiddenAddresses()
    {
        EventSubscription.Start();

        Write(RuntimeEvents.Internal.Error, "handler-failed ep=203.0.113.7:5000", new InvalidOperationException("lost [::1]:80"));

        JsonElement events = Read();
        JsonElement group = Assert.Single(events.GetProperty("Groups").EnumerateArray());
        Assert.Equal("1", group.GetProperty("Key").GetString());
        Assert.Equal("Error", group.GetProperty("Level").GetString());
        Assert.Equal("Test", group.GetProperty("Source").GetString());
        Assert.Equal("handler-failed", group.GetProperty("Event").GetString());
        Assert.Equal("System.InvalidOperationException", group.GetProperty("Exception").GetString());
        Assert.Equal("handler-failed ep=<address>", group.GetProperty("LastMessage").GetString());
        Assert.Equal(DateTimeKind.Utc, group.GetProperty("FirstUtc").GetDateTime().Kind);
        JsonElement recent = Assert.Single(events.GetProperty("Recent").EnumerateArray());
        Assert.Equal("1", recent.GetProperty("Key").GetString());
        Assert.Equal("System.InvalidOperationException: lost <address>", recent.GetProperty("Exception").GetString());
        foreach (JsonElement item in new[] { group, recent })
        {
            Assert.All(["Name", "Type", "Id"], name => Assert.False(item.TryGetProperty(name, out _)));
        }

        string text = EventSubscription.Current!.GenerateReport();
        Assert.Contains("Errors: 1", text, StringComparison.Ordinal);
        Assert.Contains("handler-failed ep=<address>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.7", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no values here")]
    [InlineData("\"quoted\"\r\nZażółć gęślą jaźń {0} 漢字")]
    public void Write_WithUnusualMessages_KeepsThemAsTheyAre(string message)
    {
        EventSubscription.Start();

        Write(RuntimeEvents.Internal.Warning, message);

        JsonElement recent = Assert.Single(Read().GetProperty("Recent").EnumerateArray());
        Assert.Equal(message, recent.GetProperty("Message").GetString());
        Assert.Equal(JsonValueKind.Null, recent.GetProperty("Exception").ValueKind);
    }

    [Fact]
    public void Write_WhenTheExceptionCannotBeRead_CountsTheEventAndThrowsNothing()
    {
        EventSubscription.Start();

        Write(RuntimeEvents.Internal.Critical, "broken", new UnreadableException());

        JsonElement events = Read();
        Assert.Equal(1, events.GetProperty("Critical").GetInt64());
        Assert.Equal(
            typeof(UnreadableException).FullName,
            Assert.Single(events.GetProperty("Recent").EnumerateArray()).GetProperty("Exception").GetString());
    }

    [Fact]
    public void WriteChunks_WhenTheLargestTextsExceedTheBudget_KeepsTheNewestEvents()
    {
        EventSubscription.Start();
        for (int i = 0; i < 60; i++)
        {
            string wide = string.Concat(Enumerable.Repeat("żółć ", 100));
            Write(RuntimeEvents.Internal.Error, $"e{(char)('a' + (i / 26))}{(char)('a' + (i % 26))} n={i} {wide}", new InvalidOperationException(wide));
        }

        List<(BufferLease Payload, RuntimeObservationTargets Written)> chunks =
            ObservationWriter.WriteChunks(RuntimeObservationTargets.EVENTS, ObservabilityLimits.MinPayloadBytes);

        using BufferLease payload = Assert.Single(chunks).Payload;
        Assert.True(payload.Length <= ObservabilityLimits.MinPayloadBytes);
        using JsonDocument document = JsonDocument.Parse(payload.Memory);
        JsonElement events = document.RootElement.GetProperty(RuntimeObservationSections.Events);
        Assert.True(events.GetProperty("_truncated").GetBoolean());
        Assert.Equal("60", events.GetProperty("Recent")[0].GetProperty("Key").GetString());
        Assert.Equal("60", events.GetProperty("Groups")[0].GetProperty("Key").GetString());
    }

    private static void Use(INetworkApplicationBuilder builder, bool events)
    {
        using ObservabilityKeyScope key = new();
        _ = builder.UseObservability(options =>
        {
            options.PrivateKeyPath = key.NewPath();
            options.HistoryEnabled = false;
            options.EventsEnabled = events;
        });
    }

    private static void Write(string level, string message, Exception? exception = null)
        => RuntimeEvents.Write(level, new DiagnosticLog("Test", message, exception));

    private static JsonElement Read()
    {
        using BufferLease lease = ObservationWriter.Write(RuntimeObservationTargets.EVENTS, out RuntimeObservationTargets written);
        Assert.Equal(RuntimeObservationTargets.EVENTS, written);
        using JsonDocument document = JsonDocument.Parse(lease.Memory);
        return document.RootElement.GetProperty(RuntimeObservationSections.Events).Clone();
    }

    private sealed class UnreadableException : Exception
    {
        public override string Message => throw new InvalidOperationException("no text");
    }

    private sealed class CountingLogger : ILogger
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (this.IsEnabled(logLevel))
            {
                _ = Interlocked.Increment(ref _count);
            }
        }
    }
}
