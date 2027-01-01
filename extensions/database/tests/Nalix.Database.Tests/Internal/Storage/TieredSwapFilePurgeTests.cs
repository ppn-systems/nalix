// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Mvcc;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Storage;

public sealed class TieredSwapFilePurgeTests
{
    private const int Rows = 640;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateSnapshot_WhenPurgingAfterDeletesAndEdits_LeavesNoOldBytesInAnyFile(bool encrypted)
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = Open(device, encrypted);
        Seed(db);
        _ = db.EvictColdPages(0L);
        byte[] swapBefore = ReadFile(device, TieredSwapFile.FileName);
        Assert.Equal(!encrypted, Contains(swapBefore, Secret(1)));

        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (ulong id = 1UL; id <= Rows; id += 2UL)
            {
                Assert.True(table.Delete(id));
                Assert.True(table.Update(new RegTieredLogRow { Id = id + 1UL, Payload = "edited" }));
            }
        });
        _ = db.EvictColdPages(0L);
        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

        foreach (string name in device.ListFiles())
        {
            byte[] content = ReadFile(device, name);
            for (int i = 1; i <= Rows; i++)
            {
                Assert.False(Contains(content, Secret(i)), $"'{name}' still holds row {i}.");
            }

            for (int offset = 0; offset + 64 <= swapBefore.Length; offset += 4096)
            {
                Assert.False(content.AsSpan().IndexOf(swapBefore.AsSpan(offset, 64)) >= 0, $"'{name}' still holds old swap bytes.");
            }
        }

        Assert.Equal(Rows / 2, CountRows(db, "edited"));
    }

    [Fact]
    public void CreateSnapshot_WhenPurgingWithoutNewCommitAfterRollbackSpilled_DeletesSwapFile()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = Open(device, encrypted: false))
        {
            Seed(db);
            _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
            _ = Assert.Throws<InvalidOperationException>(() => db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, RegTieredLogRow>().Update(new RegTieredLogRow { Id = 1UL, Payload = "rolled-back" });
                throw new InvalidOperationException("force rollback");
            }));
            db.Read(static snap => Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(Rows, out _)));
            _ = db.EvictColdPages(0L);
            Assert.True(device.FileExists(TieredSwapFile.FileName));

            _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

            Assert.False(device.FileExists(TieredSwapFile.FileName));
            Assert.Equal(Rows, CountRows(db, "secret-"));
        }

        using DatabaseDataSource reopened = Open(device, encrypted: false);
        Assert.Equal(Rows, CountRows(reopened, "secret-"));
    }

    [Fact]
    public void CreateSnapshot_WhenPurgingWithOpenMvccSnapshot_DeletesSwapFileAndKeepsReaderRows()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = Open(device, encrypted: false);
        Seed(db);
        _ = db.EvictColdPages(0L);
        using MvccSnapshot reader = db.CaptureMvccSnapshot();
        _ = db.ExecuteTransaction(static tx => tx.Table<ulong, RegTieredLogRow>().ExecuteDelete(static (in RegTieredLogRow row) => true));
        Assert.True(device.FileExists(TieredSwapFile.FileName));

        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

        Assert.False(device.FileExists(TieredSwapFile.FileName));
        int seen = 0;
        foreach (RegTieredLogRow row in reader.Scan<RegTieredLogRow>())
        {
            Assert.Equal(Secret((int)row.Id), row.Payload);
            seen++;
        }

        Assert.Equal(Rows, seen);
    }

    [Fact]
    public void CreateSnapshot_WhenPurgedSnapshotCannotBeOpened_ThrowsAndSucceedsOnRetry()
    {
        using InMemoryStorageDevice inner = new();
        FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, encrypted: false);
        Seed(db);
        _ = db.CreateSnapshot();
        _ = db.ExecuteTransaction(static tx => tx.Table<ulong, RegTieredLogRow>().Delete(1UL), out _);
        device.FailOpen = static name => name.EndsWith(".dat", StringComparison.Ordinal) ? throw new IOException("Simulated open failure.") : false;

        _ = Assert.Throws<IOException>(() => db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true));
        device.FailOpen = null;
        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

        foreach (string name in inner.ListFiles())
        {
            Assert.False(Contains(ReadFile(inner, name), Secret(1)), $"'{name}' still holds the deleted row.");
        }

        Assert.Equal(Rows - 1, CountRows(db, "secret-"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateSnapshot_WhenReplacedSnapshotCannotBeOpened_KeepsRowsReadableAndSucceedsOnRetry(bool encrypted)
    {
        using InMemoryStorageDevice inner = new();
        FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, encrypted);
        Seed(db);
        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

        // The rolled back rows leave empty pages behind, which move the index blocks in the next snapshot of the same LSN.
        _ = Assert.Throws<InvalidOperationException>(() => db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            _ = table.Update(new RegTieredLogRow { Id = 1UL, Payload = "rolled-back" });
            for (int i = 0; i < 40_000; i++)
            {
                _ = table.Insert(new RegTieredLogRow { Payload = "rolled-back" });
            }

            throw new InvalidOperationException("force rollback");
        }));
        db.Read(static snap => Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(Rows, out _)));
        _ = db.EvictColdPages(0L);
        Assert.True(inner.FileExists(TieredSwapFile.FileName));
        device.FailOpen = static name => name.EndsWith(".dat", StringComparison.Ordinal) ? throw new IOException("Simulated open failure.") : false;
        _ = Record.Exception(() => db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true));
        device.FailOpen = null;

        Assert.Equal(Rows, CountRows(db, "secret-"));
        for (ulong id = 1UL; id <= Rows; id++)
        {
            Assert.True(db.Read(id, static (snap, key) => snap.TryFindByKey<ulong, RegTieredLogRow>(key, out _)));
        }

        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        Assert.False(inner.FileExists(TieredSwapFile.FileName));
        Assert.Equal(Rows, CountRows(db, "secret-"));
    }

    [Fact]
    public void CreateSnapshot_WhenPurgingAfterFailedMove_DeletesUnfinishedSnapshot()
    {
        using InMemoryStorageDevice inner = new();
        FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, encrypted: false);
        Seed(db);
        device.FailMoves = true;
        _ = Assert.Throws<IOException>(() => db.CreateSnapshot());
        device.FailMoves = false;
        _ = db.ExecuteTransaction(static tx => tx.Table<ulong, RegTieredLogRow>().Delete(1UL), out _);

        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

        foreach (string name in inner.ListFiles())
        {
            Assert.False(Contains(ReadFile(inner, name), Secret(1)), $"'{name}' still holds the deleted row.");
        }
    }

    private static DatabaseDataSource Open(IStorageDevice device, bool encrypted)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static options =>
            {
                options.PageSlotCapacity = 64;
                options.MinResidentPagesPerTieredTable = 1;
                options.CompressSnapshots = false;
                options.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<ulong, RegTieredLogRow>();
        byte[] key = new byte[32];
        Array.Fill(key, (byte)0x42);
        return (encrypted ? builder.UseEncryption(new Bytes32(key)) : builder).Build();
    }

    private static void Seed(DatabaseDataSource db)
        => _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (int i = 1; i <= Rows; i++)
            {
                _ = table.Insert(new RegTieredLogRow { Payload = Secret(i) });
            }
        });

    private static string Secret(int id) => $"secret-{id:D6}-{(id * 7919) ^ 0x5A5A5A:X8}";

    private static int CountRows(DatabaseDataSource db, string prefix)
        => db.Read(prefix, static (snap, p) =>
        {
            int count = 0;
            foreach (RegTieredLogRow row in snap.Scan<RegTieredLogRow>())
            {
                count += row.Payload.StartsWith(p, StringComparison.Ordinal) ? 1 : 0;
            }

            return count;
        });

    private static bool Contains(byte[] content, string text) => content.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;

    private static byte[] ReadFile(InMemoryStorageDevice device, string name)
    {
        using IStorageFile file = device.OpenFile(name, writable: false);
        byte[] content = new byte[file.Length];
        Assert.Equal(content.Length, file.ReadAt(0L, content));
        return content;
    }
}
