// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests.Wal;

/// <summary>
/// Regression tests for issue #1218: in <see cref="WalSyncMode.Buffered"/> a commit first writes the buffer left by
/// earlier commits; when that write fails the failed transaction must leave no in-memory trace.
/// </summary>
public sealed class BufferedFlushFailureTests
{
    [Fact]
    public void ExecuteTransaction_WhenPendingBufferWriteFails_DoesNotExposeFailedRow()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device);
        SeedPendingBuffer(db);

        device.FailWrites = true;
        _ = Assert.Throws<IOException>(() => Insert(db, 3UL));

        Assert.False(Has(db, 3UL));
        Assert.True(Has(db, 1UL));
        Assert.True(Has(db, 2UL));
    }

    [Fact]
    public void ExecuteTransaction_WhenPendingBufferWriteFailedAndDeviceRecovers_RetrySucceedsAndPersistsEarlierCommits()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using (DatabaseDataSource db = Open(device))
        {
            SeedPendingBuffer(db);

            device.FailWrites = true;
            _ = Assert.Throws<IOException>(() => Insert(db, 3UL));

            device.FailWrites = false;
            Insert(db, 3UL);
            Insert(db, 4UL);
            Assert.Equal(4UL, db.CurrentLsn.Value);
        }

        using DatabaseDataSource reopened = Open(device);
        Assert.True(Has(reopened, 1UL));
        Assert.True(Has(reopened, 2UL));
        Assert.True(Has(reopened, 3UL));
        Assert.True(Has(reopened, 4UL));
    }

    [Fact]
    public void ExecuteTransaction_WhenPendingBufferWriteFailsOnDelete_DoesNotHideRow()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using (DatabaseDataSource db = Open(device))
        {
            SeedPendingBuffer(db);

            device.FailWrites = true;
            _ = Assert.Throws<IOException>(() => db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, IssueMsg>().Delete(1UL);
            }));

            Assert.True(Has(db, 1UL));
        }

        using DatabaseDataSource reopened = Open(device);
        Assert.True(Has(reopened, 1UL));
    }

    [Fact]
    public void CreateSnapshot_AfterPendingBufferWriteFailure_DoesNotMakeFailedTransactionDurable()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using (DatabaseDataSource db = Open(device))
        {
            SeedPendingBuffer(db);

            device.FailWrites = true;
            _ = Assert.Throws<IOException>(() => Insert(db, 3UL));

            device.FailWrites = false;
            Insert(db, 4UL);
            _ = db.CreateSnapshot();
        }

        using DatabaseDataSource reopened = Open(device);
        Assert.True(Has(reopened, 1UL));
        Assert.True(Has(reopened, 2UL));
        Assert.False(Has(reopened, 3UL));
        Assert.True(Has(reopened, 4UL));
    }

    [Fact]
    public void ExecuteTransaction_WhenCommitAppendWriteFailsAfterSavepoint_RestoresWalAndRetrySucceeds()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using (DatabaseDataSource db = Open(device, WalSyncMode.FlushPerCommit))
        {
            Insert(db, 1UL);
            Insert(db, 2UL);

            // Nothing is buffered, so the savepoint succeeds and only the commit append write fails.
            device.FailWrites = true;
            _ = Assert.Throws<IOException>(() => Insert(db, 3UL));

            Assert.False(Has(db, 3UL));
            Assert.Equal(2UL, db.CurrentLsn.Value);

            device.FailWrites = false;
            Insert(db, 3UL);
            Assert.Equal(3UL, db.CurrentLsn.Value);
        }

        using DatabaseDataSource reopened = Open(device, WalSyncMode.FlushPerCommit);
        Assert.True(Has(reopened, 1UL));
        Assert.True(Has(reopened, 2UL));
        Assert.True(Has(reopened, 3UL));
    }

    [Fact]
    public void ExecuteTransaction_WhenWalRollbackItselfFails_SwallowsItAndStillRollsBackMemory()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, WalSyncMode.FlushPerCommit);
        Insert(db, 1UL);

        device.FailWrites = true;
        device.FailSetLength = true;
        IOException ex = Assert.Throws<IOException>(() => Insert(db, 2UL));

        Assert.Contains("write failure", ex.Message, StringComparison.Ordinal);
        Assert.False(Has(db, 2UL));
        Assert.True(Has(db, 1UL));
    }

    [Fact]
    public void ExecuteTransaction_WhenWalRollbackFailed_DoesNotBringFailedTransactionBackAtReopen()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using (DatabaseDataSource db = Open(device, WalSyncMode.FlushPerCommit))
        {
            Insert(db, 1UL);

            // The frame is in the file, the flush fails and so does cutting the frame off again.
            device.FailFlushes = true;
            device.FailSetLength = true;
            _ = Assert.Throws<IOException>(() => Insert(db, 2UL));
            Assert.False(Has(db, 2UL));

            // While the frame cannot be removed nothing else is written: a commit or a checkpoint would be followed by it.
            device.FailFlushes = false;
            _ = Assert.Throws<IOException>(() => Insert(db, 3UL));
            _ = Assert.Throws<IOException>(() => db.CreateSnapshot());
            Assert.Equal(1UL, db.CurrentLsn.Value);

            device.FailSetLength = false;
        }

        using DatabaseDataSource reopened = Open(device, WalSyncMode.FlushPerCommit);
        Assert.True(Has(reopened, 1UL));
        Assert.False(Has(reopened, 2UL));
        Assert.False(Has(reopened, 3UL));
        Insert(reopened, 2UL);
        Assert.Equal(2UL, reopened.CurrentLsn.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteTransaction_WhenNewSegmentCannotBeWritten_LeavesNoBrokenSegmentBehind(bool encrypted)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using (DatabaseDataSource db = Open(device, WalSyncMode.FlushPerCommit, encrypted))
        {
            // The file of the first segment is created, but neither written nor deleted again.
            device.FailWrites = true;
            device.FailDeletes = true;
            _ = Assert.Throws<IOException>(() => Insert(db, 1UL));
            device.FailWrites = false;
            device.FailDeletes = false;

            // Takes the LSN of the failed commit without writing to the log, so the next segment gets another name.
            _ = db.ExecuteTransaction(static tx => { _ = tx.Insert(new TxEvent { Kind = "only in memory" }); });
            Insert(db, 2UL);
        }

        using DatabaseDataSource reopened = Open(device, WalSyncMode.FlushPerCommit, encrypted);
        Assert.False(Has(reopened, 1UL));
        Assert.True(Has(reopened, 2UL));
    }

    [Fact]
    public async Task ExecuteAsync_WhenFlushedCommitWasRolledBack_DoesNotMarkLaterCommitsAsSynced()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using TaskManager taskManager = new();
        using (DatabaseDataSource db = Open(device, WalSyncMode.FlushPerCommit, maxSegmentBytes: 4096L))
        {
            Insert(db, 1UL);
            await using DatabasePartition partition = new(db, taskManager);

            // The first commit of the batch reaches the disk, because the second one starts a new segment. That segment cannot be
            // created, so the whole batch is rolled back.
            device.FailOpen = static path => path == "wal_00000000000000000003.seg";
            Task[] failed = await RunAsOneBatchAsync(partition, (2UL, "two"), (3UL, new string('x', 5000)));
            Assert.All(failed, static task => Assert.IsType<UnauthorizedAccessException>(task.Exception?.InnerException));
            Assert.Equal(1UL, db.CurrentLsn.Value);
            device.FailOpen = null;

            await Task.WhenAll(await RunAsOneBatchAsync(partition, (4UL, "four"), (5UL, "five")));
            Assert.Equal(3UL, db.CurrentLsn.Value);
        }

        // Power was lost before the flush of the last two commits, and only the later one had reached the disk.
        using (IStorageFile log = inner.OpenFile(inner.ListFiles().Single(static f => f.EndsWith(".seg", StringComparison.Ordinal)), writable: true))
        {
            byte[] content = new byte[log.Length];
            Assert.Equal(content.Length, log.ReadAt(0L, content));
            int last = content.AsSpan().LastIndexOf("NLXC"u8);
            int previous = content.AsSpan(0, last).LastIndexOf("NLXC"u8);
            log.WriteAt(previous, new byte[last - previous]);
        }

        using DatabaseDataSource reopened = Open(device, WalSyncMode.FlushPerCommit);
        Assert.True(Has(reopened, 1UL));
        Assert.Equal(1UL, reopened.CurrentLsn.Value);
    }

    /// <summary>Commits one transaction for each row in one batch and returns the tasks, all of them finished.</summary>
    private static async Task<Task[]> RunAsOneBatchAsync(DatabasePartition partition, params (ulong Id, string Body)[] rows)
    {
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        Task gate = partition.ExecuteAsync(_ =>
        {
            entered.Set();
            release.Wait();
        }).AsTask();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Task[] commits = [.. rows.Select(row => partition.ExecuteAsync(tx =>
        {
            _ = tx.Insert(new IssueMsg { Id = row.Id, Body = row.Body });
        }).AsTask())];
        release.Set();
        await gate;
        _ = await Task.WhenAny(Task.WhenAll(commits));
        return commits;
    }

    private static DatabaseDataSource Open(
        FaultyStorageDevice device,
        WalSyncMode mode = WalSyncMode.Buffered,
        bool encrypted = false,
        long? maxSegmentBytes = null)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(opts =>
            {
                opts.SyncMode = mode;
                opts.WalFlushIntervalMs = 0;
                opts.MaxWalSegmentBytes = maxSegmentBytes ?? opts.MaxWalSegmentBytes;
            })
            .RegisterTable<IssueMsg>()
            .RegisterTable<TxEvent>();
        if (encrypted)
        {
            byte[] key = new byte[32];
            key[0] = 1;
            _ = builder.UseEncryption(key.AsSpan());
        }

        return builder.Build();
    }

    private static void SeedPendingBuffer(DatabaseDataSource db)
    {
        Insert(db, 1UL);
        Insert(db, 2UL);
    }

    private static void Insert(DatabaseDataSource db, ulong id)
        => db.ExecuteTransaction(id, static (tx, key) =>
        {
            _ = tx.Insert(new IssueMsg { Id = key, Body = "row " + key });
        });

    private static bool Has(DatabaseDataSource db, ulong id)
        => db.Read(id, static (snap, key) => snap.TryFindByKey<ulong, IssueMsg>(key, out _));
}
