// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Concurrency;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests;

public sealed class DatabaseMaintenanceTimerTests
{
    [Fact]
    public void AutoCheckpoint_WithoutPartition_WritesSnapshotAndPrunesLog()
    {
        ManualTimerProvider clock = new();
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = Open(device, clock, static options => options.AutoCheckpointIntervalSeconds = 300);
        WalTestStore.Insert(db, 1UL, 20UL);

        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.Empty(Snapshots(device));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["snap_00000000000000000020.dat"], Snapshots(device));
        Assert.DoesNotContain(device.ListFiles(), static name => name.EndsWith(".seg", StringComparison.Ordinal));
    }

    [Fact]
    public void AutoCheckpoint_NothingCommittedSinceLast_WritesNoSnapshot()
    {
        ManualTimerProvider clock = new();
        using InMemoryStorageDevice files = new();
        FaultyStorageDevice device = new(files);
        using DatabaseDataSource db = Open(device, clock, static options => options.AutoCheckpointIntervalSeconds = 1);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Empty(Snapshots(files));

        WalTestStore.Insert(db, 1UL);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["snap_00000000000000000001.dat"], Snapshots(files));

        // A further checkpoint would fail and show up in the report.
        device.FailWrites = true;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Contains("checkpointFailure=none", db.GenerateReport(), StringComparison.Ordinal);

        device.FailWrites = false;
        WalTestStore.Insert(db, 2UL);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, Snapshots(files).Length);
    }

    [Fact]
    public void AutoCheckpoint_FailedRun_IsReportedAndRepeated()
    {
        ManualTimerProvider clock = new();
        using InMemoryStorageDevice files = new();
        FaultyStorageDevice device = new(files);
        using DatabaseDataSource db = Open(device, clock, static options => options.AutoCheckpointIntervalSeconds = 1);
        WalTestStore.Insert(db, 1UL);

        device.FailWrites = true;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(Snapshots(files));
        Assert.Contains("checkpointFailure=Simulated write failure", db.GenerateReport(), StringComparison.Ordinal);

        device.FailWrites = false;
        clock.Advance(TimeSpan.FromSeconds(1));
        _ = Assert.Single(Snapshots(files));
        Assert.Contains("checkpointFailure=none", db.GenerateReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void WalFlushInterval_WithoutPartition_MakesBufferedCommitsDurable()
    {
        ManualTimerProvider clock = new();
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = Open(device, clock, static options =>
        {
            options.SyncMode = WalSyncMode.Buffered;
            options.WalFlushIntervalMs = 50;
        });
        WalTestStore.Insert(db, 1UL);
        Assert.DoesNotContain("walBuffered=0B", db.GenerateReport(), StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromMilliseconds(50));

        Assert.Contains("walBuffered=0B", db.GenerateReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void Dispose_RunningTimers_StopsThem()
    {
        ManualTimerProvider clock = new();
        using InMemoryStorageDevice device = new();
        DatabaseDataSource db = Open(device, clock, static options =>
        {
            options.SyncMode = WalSyncMode.Buffered;
            options.AutoCheckpointIntervalSeconds = 1;
        });
        Assert.Equal(2, clock.ActiveTimerCount);
        WalTestStore.Insert(db, 1UL);

        db.Dispose();
        Assert.Equal(0, clock.ActiveTimerCount);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(Snapshots(device));
    }

    [Fact]
    public async Task Timers_PartitionOnSameDataSource_AreNotStartedTwice()
    {
        ManualTimerProvider clock = new();
        using TaskManager taskManager = new();
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = Open(device, clock, static options =>
        {
            options.SyncMode = WalSyncMode.Buffered;
            options.AutoCheckpointIntervalSeconds = 1;
        });

        await using DatabasePartition partition = new(db, taskManager);

        IReadOnlyCollection<IRecurringHandle> recurring = taskManager.GetRecurring();
        Assert.DoesNotContain(recurring, static handle => handle.Name.StartsWith("db.", StringComparison.Ordinal));
        Assert.Equal(2, clock.ActiveTimerCount);
    }

    private static DatabaseDataSource Open(
        Abstractions.Storage.IStorageDevice device,
        ManualTimerProvider clock,
        Action<DatabaseOptions> configure)
        => new DatabaseDataSourceBuilder()
            .Configure(configure)
            .UseStorageDevice(device)
            .UseTimeProvider(clock)
            .RegisterTable<IssueMsg>()
            .RegisterTable<IssueBlobRow>()
            .Build();

    private static string[] Snapshots(InMemoryStorageDevice device)
        => [.. device.ListFiles().Where(static name => name.StartsWith("snap_", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
}
