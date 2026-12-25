// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nalix.Observability.Internal;
using Nalix.Observability.Internal.Events;

namespace Nalix.Observability.Tests.Internal.Events;

/// <summary>
/// Verifies what <see cref="EventMemory"/> remembers: totals, groups, recent events and what it forgets.
/// </summary>
public sealed class EventMemoryTests
{
    private static readonly DateTime s_start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(20261225)]
    public void Add_WhenManyKindsAreReported_MatchesAModelThatKeepsEverything(int seed)
    {
        Random random = new(seed);
        List<(int Kind, string Message, DateTime Utc)> reports = [];
        List<List<int>> groups = [];
        long forgotten = 0;
        EventMemory memory = new();

        for (int i = 0; i < 20_000; i++)
        {
            // Mostly a few frequent kinds, so that groups live long, and many rare ones that push others out.
            int kind = random.Next(100) < 70 ? random.Next(20) : random.Next(80);
            string message = $"{NameOf(kind)} id={random.Next(1000)} seq={i}";
            DateTime utc = s_start.AddSeconds(i);
            (LogLevel level, string source, string? exception) = Kind(kind);

            memory.Add(level, source, message, exception, exception is null ? null : $"{exception}: {i}", utc);
            reports.Add((kind, message, utc));

            List<int>? group = groups.Find(g => reports[g[0]].Kind == kind);
            if (group is null)
            {
                if (groups.Count == 50)
                {
                    _ = groups.Remove(groups.MinBy(static g => g[^1])!);
                    forgotten++;
                }

                group = [];
                groups.Add(group);
            }

            group.Add(i);
        }

        EventMemory.Snapshot s = memory.Take();

        Assert.True(forgotten > 100);
        Assert.Equal(forgotten, s.ForgottenGroups);
        Assert.Equal(reports.LongCount(r => Kind(r.Kind).Level == LogLevel.Critical), s.Critical);
        Assert.Equal(reports.LongCount(r => Kind(r.Kind).Level == LogLevel.Error), s.Errors);
        Assert.Equal(reports.LongCount(r => Kind(r.Kind).Level == LogLevel.Warning), s.Warnings);

        List<List<int>> expected = [.. groups.OrderByDescending(static g => g[^1])];
        Assert.Equal(
            expected.Select(g =>
            {
                int kind = reports[g[0]].Kind;
                (LogLevel level, string source, string? exception) = Kind(kind);
                return (level, source, NameOf(kind), exception, (long)g.Count, reports[g[0]].Utc, reports[g[^1]].Utc, reports[g[^1]].Message);
            }),
            s.Groups.Select(static g => (g.Key.Level, g.Key.Source, g.Key.Event, g.Key.Exception, g.Count, g.FirstUtc, g.LastUtc, g.LastMessage)));
        Assert.Equal(s.Groups.Length, s.Groups.Select(static g => g.Serial).Distinct().Count());

        Assert.Equal(
            Enumerable.Range(0, 50).Select(n => reports.Count - 1 - n).Select(i =>
            {
                (LogLevel level, string source, string? exception) = Kind(reports[i].Kind);
                return ((long)i + 1, reports[i].Utc, level, source, reports[i].Message, exception is null ? null : $"{exception}: {i}");
            }),
            s.Recent.Select(static e => (e.Serial, e.TimeUtc, e.Level, e.Source, e.Message, e.Exception)));
    }

    [Theory]
    [InlineData(" endpoint={0} current=10 limit=10 suppressed-count=0", "endpoint")]
    [InlineData(" address={0} ban-count=1 banned-until=12/25/2026 12:30:45 suppressed-count=0", "address")]
    public void Add_WhenAConnectionGuardMessageBeginsWithAnAddress_GroupsByTheKey(string format, string name)
    {
        EventMemory memory = new();

        for (int i = 0; i < 200; i++)
        {
            string address = i % 2 == 0 ? $"203.0.{i}.7" : $"2001:db8::{i:x}";
            memory.Add(LogLevel.Warning, "NW.ConnectionGuard", string.Format(CultureInfo.InvariantCulture, format, address), null, null, s_start);
        }

        EventMemory.Group group = Assert.Single(memory.Take().Groups);
        Assert.Equal(name, group.Key.Event);
        Assert.Equal(200, group.Count);
    }

    [Theory]
    [InlineData("handler-failed opcode=4660", "handler-failed")]
    [InlineData("could not open the file", "could not open the file")]
    [InlineData("channel-full port=8080 dropped", "channel-full")]
    [InlineData("retry 3 of five", "retry")]
    [InlineData("X25519 failed", "X25519")]
    [InlineData("key=value first", "key")]
    [InlineData("  spaced\r\n  out\tname=1", "spaced out")]
    [InlineData("", "")]
    public void Add_WhenNamingAnEvent_TakesTheWordsBeforeTheFirstValue(string message, string name)
    {
        EventMemory memory = new();

        memory.Add(LogLevel.Error, "Test", message, null, null, s_start);

        Assert.Equal(name, Assert.Single(memory.Take().Groups).Key.Event);
    }

    [Fact]
    public void Add_WhenAMessageIsTooLong_CutsItAtTheLastSpace()
    {
        EventMemory memory = new();
        string head = new string('a', 100) + " " + new string('b', 149);

        memory.Add(LogLevel.Error, "Test", head + " ep=203.0.113.7:5000 tail", null, null, s_start);
        memory.Add(LogLevel.Error, "Test", new string('x', 10_000), null, null, s_start);
        memory.Add(LogLevel.Error, "Test", new string('y', 255) + "\U0001F600" + "z", null, null, s_start);
        memory.Add(LogLevel.Error, "Test", new string('z', 256), null, null, s_start);

        EventMemory.Entry[] recent = memory.Take().Recent;
        Assert.Equal(new string('z', 256), recent[0].Message);
        Assert.Equal(new string('y', 255), recent[1].Message);
        Assert.Equal(new string('x', 256), recent[2].Message);
        Assert.Equal(head, recent[3].Message);
    }

    [Fact]
    public async Task Add_WhenFourThreadsReportWhileReportsAreWritten_StaysConsistentAndLosesNothing()
    {
        EventMemory memory = new();
        EventReport report = new(memory);
        Task[] writers =
        [
            .. Enumerable.Range(0, 4).Select(t => Task.Factory.StartNew(
                () =>
                {
                    for (int i = 0; i < 50_000; i++)
                    {
                        LogLevel level = (LogLevel)((int)LogLevel.Warning + (i % 3));
                        memory.Add(level, "Test", $"kind-{(char)('a' + (i % 13))} thread={t}", null, null, s_start);
                    }
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
        ];
        Task all = Task.WhenAll(writers);

        do
        {
            using BufferWriter buffer = new(4096);
            using (Utf8JsonWriter writer = new(buffer))
            {
                report.WriteReportData(writer);
            }

            using JsonDocument document = JsonDocument.Parse(buffer.WrittenSpan.ToArray());
            JsonElement root = document.RootElement;
            Assert.Equal(0, root.GetProperty("ForgottenGroups").GetInt64());
            Assert.Equal(
                root.GetProperty("Critical").GetInt64() + root.GetProperty("Errors").GetInt64() + root.GetProperty("Warnings").GetInt64(),
                root.GetProperty("Groups").EnumerateArray().Sum(static g => g.GetProperty("Count").GetInt64()));
        }
        while (!all.IsCompleted);

        await all;
        EventMemory.Snapshot s = memory.Take();
        Assert.Equal(200_000, s.Critical + s.Errors + s.Warnings);
        Assert.Equal(200_000, s.Groups.Sum(static g => g.Count));
    }

    private static (LogLevel Level, string Source, string? Exception) Kind(int kind)
        => ((LogLevel)((int)LogLevel.Warning + (kind % 3)), $"Source{kind % 4}", kind % 5 == 0 ? $"App.Failure{kind % 7}" : null);

    // Kinds 0 and 40 (and so on) share name and source but differ in level or exception: they stay apart.
    private static string NameOf(int kind) => $"event-{(char)('a' + (kind % 40 / 26))}{(char)('a' + (kind % 40 % 26))}{(kind >= 40 ? " again" : "")}";
}
