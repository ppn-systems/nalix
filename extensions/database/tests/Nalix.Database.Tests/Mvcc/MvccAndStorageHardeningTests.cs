// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Mvcc;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Mvcc;

public sealed class MvccAndStorageHardeningTests
{
    [Fact]
    public void Insert_WithNullStringPrimaryKey_ThrowsAndLeavesZeroPhantomRows()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<string, StringKeyRow>()
            .Build();

        Exception? thrown = Record.Exception(() =>
            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<string, StringKeyRow>().Insert(new StringKeyRow { Key = null!, Value = 42 });
            }));

        Assert.True(thrown is ArgumentNullException or ArgumentException);

        db.Read(static snap =>
        {
            Assert.Equal(0, snap.Count<string, StringKeyRow>());
            int scanned = 0;
            foreach (StringKeyRow _ in snap.Scan<string, StringKeyRow>())
            {
                scanned++;
            }

            Assert.Equal(0, scanned);
        });

        using MvccSnapshot mvcc = db.CaptureMvccSnapshot();
        Assert.Equal(0, mvcc.Count<StringKeyRow>());
        int mvccScanned = 0;
        foreach (StringKeyRow _ in mvcc.Scan<StringKeyRow>())
        {
            mvccScanned++;
        }

        Assert.Equal(0, mvccScanned);
    }

    [Fact]
    public void MoveNext_AfterMvccSnapshotDisposed_ThrowsObjectDisposedException()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<ulong, ArenaPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new ArenaPlayer { Name = "mvcc_1", GuildId = 1U, Score = 10 });
            _ = tx.Insert(new ArenaPlayer { Name = "mvcc_2", GuildId = 1U, Score = 20 });
        });

        MvccSnapshot mvcc = db.CaptureMvccSnapshot();
        MvccRowCursor<ArenaPlayer> cursor = mvcc.Scan<ArenaPlayer>();
        Assert.True(cursor.MoveNext());

        mvcc.Dispose();

        bool threwDisposed = false;
        try
        {
            _ = cursor.MoveNext();
        }
        catch (ObjectDisposedException)
        {
            threwDisposed = true;
        }

        Assert.True(threwDisposed);
    }

    [Fact]
    public void DatabaseFileStore_WhenCalledInReadOrWriteScopes_EnforcesScopeRules()
    {
        using TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(static b => _ = b.UseVolatileMemory());
        BlobId initialId = db.Files.Put("initial_payload"u8, "initial.bin", compress: false);

        _ = db.Read(initialId, (snap, id) =>
        {
            _ = Assert.Throws<InvalidOperationException>(() => _ = db.Files.Put("blocked"u8, "blocked.bin", compress: false));
            _ = Assert.Throws<InvalidOperationException>(() => _ = db.Files.Delete(id));
            return 0;
        });

        BlobId txBlobId = BlobId.Empty;
        _ = db.DataSource.ExecuteTransaction((db, initialId), (tx, state) =>
        {
            txBlobId = state.db.Files.Put("inside_tx_payload"u8, "tx.bin", compress: false);
            _ = Assert.Throws<InvalidOperationException>(() => _ = state.db.Files.Delete(state.initialId));
        });

        Assert.False(txBlobId.IsEmpty);
        Assert.True(db.Files.Exists(txBlobId));
        Assert.True(db.Files.Exists(initialId));
    }

    [Fact]
    public void Cursors_WhenTableMutatedMidEnumeration_ThrowInvalidOperationException()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<ulong, ArenaPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new ArenaPlayer { Name = "p1", GuildId = 1U, Score = 10 });
            _ = tx.Insert(new ArenaPlayer { Name = "p2", GuildId = 1U, Score = 20 });
            _ = tx.Insert(new ArenaPlayer { Name = "p3", GuildId = 2U, Score = 30 });
        });

        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, ArenaPlayer> table = tx.Table<ulong, ArenaPlayer>();

            TableRowCursor<ArenaPlayer> scanCursor = table.Scan();
            Assert.True(scanCursor.MoveNext());
            _ = table.Insert(new ArenaPlayer { Name = "p4", GuildId = 1U, Score = 40 });
            bool scanThrew = false;
            try
            {
                _ = scanCursor.MoveNext();
            }
            catch (InvalidOperationException)
            {
                scanThrew = true;
            }

            Assert.True(scanThrew);

            IndexRowCursor<ArenaPlayer> indexCursor = table.QueryIndex(ArenaPlayer.IndexByName, "p1");
            Assert.True(indexCursor.MoveNext());
            _ = table.Insert(new ArenaPlayer { Name = "p5", GuildId = 1U, Score = 50 });
            bool indexThrew = false;
            try
            {
                _ = indexCursor.MoveNext();
            }
            catch (InvalidOperationException)
            {
                indexThrew = true;
            }

            Assert.True(indexThrew);

            RangeRowCursor<ArenaPlayer, int> rangeCursor = table.QueryRange(ArenaPlayer.IndexByScore, 10, 100);
            Assert.True(rangeCursor.MoveNext());
            _ = table.Insert(new ArenaPlayer { Name = "p6", GuildId = 1U, Score = 60 });
            bool rangeThrew = false;
            try
            {
                _ = rangeCursor.MoveNext();
            }
            catch (InvalidOperationException)
            {
                rangeThrew = true;
            }

            Assert.True(rangeThrew);
        });
    }

    [Fact]
    public void ExecuteDeleteByRange_WithMatchingBounds_DeletesRangeAtomically()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<ulong, ArenaPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            for (int i = 1; i <= 6; i++)
            {
                _ = tx.Insert(new ArenaPlayer
                {
                    Name = $"range_{i}",
                    GuildId = 1U,
                    Score = i * 10
                });
            }
        });

        int deleted = db.ExecuteTransaction(static tx =>
            tx.Table<ulong, ArenaPlayer>().ExecuteDeleteByRange(
                ArenaPlayer.IndexByScore,
                min: 20,
                max: 50,
                includeMin: true,
                includeMax: false), out _);

        Assert.Equal(3, deleted);

        db.Read(static snap =>
        {
            Assert.Equal(3, snap.Count<ulong, ArenaPlayer>());
            Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(1UL, out _));
            Assert.False(snap.TryFindByKey<ulong, ArenaPlayer>(2UL, out _));
            Assert.False(snap.TryFindByKey<ulong, ArenaPlayer>(3UL, out _));
            Assert.False(snap.TryFindByKey<ulong, ArenaPlayer>(4UL, out _));
            Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(5UL, out _));
            Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(6UL, out _));
        });
    }

    [Fact]
    public void ScopeEscape_WhenSnapshotOrTransactionAccessedOutsideScope_ThrowsInvalidOperationException()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<uint, HardeningFaction>()
            .Build();

        ReadOnlySnapshot escapedSnap = default;
        db.Read(snap => escapedSnap = snap);

        _ = Assert.Throws<InvalidOperationException>(() => _ = escapedSnap.Count<uint, HardeningFaction>());

        DatabaseTransaction escapedTx = default;
        _ = db.ExecuteTransaction(tx => escapedTx = tx);

        _ = Assert.Throws<InvalidOperationException>(() =>
            _ = escapedTx.Table<uint, HardeningFaction>().Insert(new HardeningFaction { Id = 1U, Name = "Escaped" }));
    }
}
