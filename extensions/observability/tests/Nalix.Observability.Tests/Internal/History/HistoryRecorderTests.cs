// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Contracts;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies what <see cref="HistoryRecorder"/> records per sample and how it applies retention.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryRecorderTests : IDisposable
{
    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Sample_WhenTwoSamplesTaken_RecordsProcessFieldsAndDerivedRates()
    {
        using HistoryRecorder recorder = _directory.CreateRecorder();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        recorder.Sample(now, 0);
        recorder.Sample(now + 1_000, 1_000);

        using BufferLease lease = HistoryQuery.Catalog(recorder, now - 1, now + 2_000);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        string[] metrics = [.. json.RootElement.GetProperty("metrics").EnumerateArray().Select(m => m.GetString()!)];

        Assert.Contains("Process.WorkingSetBytes", metrics);
        Assert.Contains("Process.CpuPercent", metrics);
        Assert.Contains("Process.AllocationBytesPerSecond", metrics);
        Assert.Contains("Process.GcPerSecond", metrics);
        Assert.DoesNotContain(metrics, m => m.Contains('[', StringComparison.Ordinal));
    }

    [Fact]
    public void Sample_WhenOneFullCollectionRunsBetweenSamples_CountsItOnce()
    {
        using HistoryRecorder recorder = _directory.CreateRecorder();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        int before = GC.CollectionCount(0);
        recorder.Sample(now, 0);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        recorder.Sample(now + 1_000, 1_000);
        int collections = GC.CollectionCount(0) - before;

        using BufferLease lease = HistoryQuery.Series(recorder, now, now + 1_999, 1, ["Process.GcPerSecond"]);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        double rate = json.RootElement.GetProperty("series").GetProperty("Process.GcPerSecond").GetProperty("max")[0].GetDouble();

        // Gen0's count already includes every gen1 and gen2 collection, so one second with a single full GC
        // (plus whatever ran on its own) is at most that many collections per second, not one per generation.
        Assert.InRange(rate, 1, collections);
    }

    [Fact]
    public void Sample_WhenProcessIsNotRecorded_DoesNotRecordGcRate()
    {
        using HistoryRecorder recorder = _directory.CreateRecorder(targets: RuntimeObservationTargets.CONNECTIONS);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        recorder.Sample(now, 0);
        recorder.Sample(now + 1_000, 1_000);
        recorder.Sample(now + 2_000, 2_000);

        using BufferLease lease = HistoryQuery.Catalog(recorder, now - 1, now + 3_000);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        string[] metrics = [.. json.RootElement.GetProperty("metrics").EnumerateArray().Select(m => m.GetString()!)];

        // No Process section was sampled, so there is no GC count to derive a rate from.
        Assert.DoesNotContain(metrics, m => m.StartsWith("Process.", StringComparison.Ordinal));
    }

    [Fact]
    public void Sample_AfterDispose_DoesNotReopenDayFile()
    {
        HistoryRecorder recorder = _directory.CreateRecorder();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        recorder.Sample(now);
        recorder.Dispose();

        string day = Path.Combine(_directory.FullPath, HistoryFormat.FileName(HistoryFormat.DayOf(now)));
        long length = new FileInfo(day).Length;

        // A recurring tick that was already running when Dispose cancelled the job reaches Sample afterwards.
        recorder.Sample(now + 1_000);

        Assert.Equal(length, new FileInfo(day).Length);
    }

    [Fact]
    public void Sample_WhenDayChanges_DeletesFilesOlderThanRetention()
    {
        _ = Directory.CreateDirectory(_directory.FullPath);
        string old = Path.Combine(_directory.FullPath, HistoryFormat.FileName(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10)));
        string kept = Path.Combine(_directory.FullPath, HistoryFormat.FileName(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)));
        File.WriteAllBytes(old, HistoryFormat.Magic.ToArray());
        File.WriteAllBytes(kept, HistoryFormat.Magic.ToArray());

        using HistoryRecorder recorder = _directory.CreateRecorder(retentionDays: 3);
        recorder.Sample(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void Sample_WhenRetentionIsLongerThanTheCalendar_KeepsOldFilesAndRecords()
    {
        _ = Directory.CreateDirectory(_directory.FullPath);
        string old = Path.Combine(_directory.FullPath, HistoryFormat.FileName(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10)));
        File.WriteAllBytes(old, HistoryFormat.Magic.ToArray());

        // "Keep everything": the oldest day to keep would fall before DateOnly.MinValue.
        using HistoryRecorder recorder = _directory.CreateRecorder(retentionDays: int.MaxValue);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        recorder.Sample(now);

        Assert.True(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(_directory.FullPath, HistoryFormat.FileName(HistoryFormat.DayOf(now)))));
    }

    [Fact]
    public async Task UseObservability_DoesNotStartBeforeBuild_AndStopsWhenAppDisposes()
    {
        HistoryRecorder.Current?.Dispose();
        _ = Directory.CreateDirectory(_directory.FullPath);
        string keyPath = Path.Combine(_directory.FullPath, "obs-test.key");
        File.WriteAllText(keyPath, new string('1', 64));

        Nalix.Hosting.INetworkApplicationBuilder builder = Nalix.Hosting.NetworkApplication.CreateBuilder()
            .UseObservability(o =>
            {
                o.PrivateKeyPath = keyPath;
                o.HistoryEnabled = true;
                o.HistoryDirectory = _directory.FullPath;
                o.HistoryInterval = TimeSpan.FromMilliseconds(200);
            });

        // Must NOT eagerly start recording before Build() / ActivateAsync().
        Assert.Null(HistoryRecorder.Current);

        await using (Nalix.Hosting.NetworkApplication app = builder.Build())
        {
            System.Reflection.FieldInfo listenersField = typeof(Nalix.Hosting.NetworkApplication)
                .GetField("_listeners", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            System.Collections.Generic.List<Nalix.Abstractions.Networking.IListener> listeners = (System.Collections.Generic.List<Nalix.Abstractions.Networking.IListener>) listenersField.GetValue(app)!;

            await app.ActivateAsync();
            Assert.NotNull(HistoryRecorder.Current);

            Nalix.Abstractions.Networking.IListener recorderListener = Assert.Single(listeners);
            Assert.Contains("active", recorderListener.GenerateReport(), StringComparison.OrdinalIgnoreCase);

            using (MemoryStream ms = new MemoryStream())
            {
                using (Utf8JsonWriter writer = new Utf8JsonWriter(ms))
                {
                    recorderListener.WriteReportData(writer);
                }

                using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
                Assert.True(doc.RootElement.GetProperty("active").GetBoolean());
            }

            recorderListener.Deactivate();
            Assert.Null(HistoryRecorder.Current);
            Assert.Contains("inactive", recorderListener.GenerateReport(), StringComparison.OrdinalIgnoreCase);

            using (MemoryStream ms = new MemoryStream())
            {
                using (Utf8JsonWriter writer = new Utf8JsonWriter(ms))
                {
                    recorderListener.WriteReportData(writer);
                }

                using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
                Assert.False(doc.RootElement.GetProperty("active").GetBoolean());
            }
        }

        // After app shutdown/dispose, recorder and recurring task must be stopped & file handles closed.
        Assert.Null(HistoryRecorder.Current);
    }
}
