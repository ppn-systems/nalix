// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Tests.TestSupport;
using Xunit;

namespace Nalix.Database.Tests;

/// <summary>
/// Damage that is noticed long after the open, because the store was opened without reading every tiered page.
/// </summary>
public sealed class DatabaseDamagedPageTests : IDisposable
{
    private const int RowCount = 3000;
    private const int Actors = 7;

    private readonly string _directory = System.IO.Directory.CreateTempSubdirectory("nalix-damaged-page").FullName;
    private readonly SteppingTimeProvider _time = new(new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero));

    public void Dispose() => System.IO.Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateSnapshot_PageDamaged_TellsTablePageAndKeys(bool encrypted)
    {
        this.CreateDamagedStore(encrypted);
        using DatabaseDataSource db = this.Open(encrypted);
        Assert.Empty(db.DamagedPages);
        Insert(db, "later");

        DatabasePageDamagedException damage = Assert.Throws<DatabasePageDamagedException>(() => db.CreateSnapshot());

        DatabaseDamagedPage page = damage.Page;
        Assert.Equal("cold_audit_logs", page.Table);
        Assert.NotNull(page.PageId);
        ulong lowest = Assert.IsType<ulong>(page.LowestKey);
        ulong highest = Assert.IsType<ulong>(page.HighestKey);
        Assert.Equal((ulong)page.RowCount, highest - lowest + 1UL);
        _ = Assert.Throws<DatabasePageDamagedException>(() => ReadRow(db, lowest));
        _ = Assert.Throws<DatabasePageDamagedException>(() => ReadRow(db, highest));
        Assert.Equal("later", ReadRow(db, RowCount + 1UL));
        Assert.Equal(page, Assert.Single(db.DamagedPages));
        Assert.Contains("damagedPages=cold_audit_logs/", db.GenerateReport(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_DamageFoundInEarlierRun_IsKnownWithItsTime(bool encrypted)
    {
        this.CreateDamagedStore(encrypted);
        DatabaseDamagedPage[] before;
        using (DatabaseDataSource db = this.Open(encrypted))
        {
            _ = Assert.Throws<DatabasePageDamagedException>(db.VerifyTieredIntegrity);
            before = [.. db.DamagedPages];
        }

        _time.AdvanceMilliseconds(3L * 24 * 60 * 60 * 1000);
        using DatabaseDataSource reopened = this.Open(encrypted);

        Assert.NotEmpty(before);
        Assert.Equal(before, reopened.DamagedPages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DropDamagedPages_PageDamaged_ReturnsLostRowsAndCheckpointsAgain(bool encrypted)
    {
        this.CreateDamagedStore(encrypted);
        int lost;
        ulong lostKey;
        using (DatabaseDataSource db = this.Open(encrypted))
        {
            _ = Assert.Throws<DatabasePageDamagedException>(db.VerifyTieredIntegrity);
            int expected = db.DamagedPages.Sum(static page => page.RowCount);
            lostKey = (ulong)db.DamagedPages[0].LowestKey!;

            lost = db.DropDamagedPages();

            Assert.True(lost > 0);
            Assert.Equal(expected, lost);
            Assert.Empty(db.DamagedPages);
            AssertConsistent(db, RowCount - lost);
            Assert.Null(ReadRow(db, lostKey));

            // The application loads a lost row again, and its key and index entries are free.
            db.ExecuteTransaction(tx => tx.Table<ulong, ColdAuditLogRow>().Upsert(Row(lostKey, "again")));
            _ = db.CreateSnapshot();
        }

        using DatabaseDataSource reopened = this.Open(encrypted, verify: true);
        AssertConsistent(reopened, RowCount - lost + 1);
        Assert.Equal("again", ReadRow(reopened, lostKey));
    }

    [Fact]
    public void DropDamagedPages_IndexBlockDamaged_LosesNoRow()
    {
        this.CreateStore(encrypted: false);
        string snapshot = this.SnapshotFile();
        FlipBit(snapshot, FindIndexBlock(snapshot));
        using DatabaseDataSource db = this.Open(encrypted: false);
        DatabasePageDamagedException damage = Assert.Throws<DatabasePageDamagedException>(db.VerifyTieredIntegrity);
        Assert.Null(damage.Page.PageId);

        Assert.Equal(0, db.DropDamagedPages());

        Assert.Empty(db.DamagedPages);
        AssertConsistent(db, RowCount);
        db.VerifyTieredIntegrity();
    }

    [Fact]
    public void DropDamagedPages_NothingDamaged_ChangesNothing()
    {
        this.CreateStore(encrypted: false);
        string snapshot = this.SnapshotFile();
        byte[] before = File.ReadAllBytes(snapshot);
        using DatabaseDataSource db = this.Open(encrypted: false);

        Assert.Equal(0, db.DropDamagedPages());

        AssertConsistent(db, RowCount);
        Assert.Equal(snapshot, this.SnapshotFile());
        Assert.Equal(before, File.ReadAllBytes(snapshot));
    }

    [Fact]
    public void CreateSnapshot_DamagedPageStillInMemory_RepairsIt()
    {
        this.CreateStore(encrypted: false);
        string snapshot = this.SnapshotFile();
        using (DatabaseDataSource db = this.Open(encrypted: false))
        {
            Assert.Equal("message 1", ReadRow(db, 1UL));
            FlipBit(snapshot, offset: 80L);
            Insert(db, "later");

            _ = db.CreateSnapshot();

            Assert.Empty(db.DamagedPages);
        }

        using DatabaseDataSource reopened = this.Open(encrypted: false, verify: true);
        AssertConsistent(reopened, RowCount + 1);
    }

    [Fact]
    public void Open_RecordOfDamageIsDamaged_IgnoresIt()
    {
        this.CreateDamagedStore(encrypted: false);
        using (DatabaseDataSource db = this.Open(encrypted: false))
        {
            _ = Assert.Throws<DatabasePageDamagedException>(db.VerifyTieredIntegrity);
        }

        FlipBit(Path.Combine(_directory, DamagedPageRegistry.FileName), offset: 9L);
        using DatabaseDataSource reopened = this.Open(encrypted: false);

        Assert.Empty(reopened.DamagedPages);
        Assert.True(reopened.DropDamagedPages() > 0);
        AssertConsistent(reopened, reopened.Read(static snap => snap.Count<ulong, ColdAuditLogRow>()));
        Assert.False(File.Exists(Path.Combine(_directory, DamagedPageRegistry.FileName)));
    }

    private static ColdAuditLogRow Row(ulong id, string message)
        => new() { Id = id, ActorId = (uint)(id % Actors), TimestampMs = (long)id * 10L, Message = message };

    private static void Insert(DatabaseDataSource db, string message)
        => db.ExecuteTransaction(tx => tx.Table<ulong, ColdAuditLogRow>().Insert(Row(0UL, message)));

    private static string? ReadRow(DatabaseDataSource db, ulong id)
        => db.Read(snap => snap.TryFindByKey(id, out ColdAuditLogRow row) ? row.Message : null);

    private static void AssertConsistent(DatabaseDataSource db, int expectedRows)
        => db.Read(snap =>
        {
            HashSet<ulong> scanned = [];
            foreach (ColdAuditLogRow row in snap.Scan<ulong, ColdAuditLogRow>())
            {
                Assert.True(scanned.Add(row.Id));
            }

            int byTime = 0;
            foreach (ColdAuditLogRow row in snap.Table<ulong, ColdAuditLogRow>()
                .WhereRange(ColdAuditLogRow.IndexByTimestampMs, long.MinValue, long.MaxValue))
            {
                Assert.Contains(row.Id, scanned);
                byTime++;
            }

            int byActor = 0;
            for (uint actor = 0; actor < Actors; actor++)
            {
                foreach (ColdAuditLogRow row in snap.Table<ulong, ColdAuditLogRow>().WhereIndex(ColdAuditLogRow.IndexByActorId, actor))
                {
                    Assert.Contains(row.Id, scanned);
                    byActor++;
                }
            }

            Assert.Equal((expectedRows, expectedRows, expectedRows, expectedRows), (scanned.Count, byTime, byActor, snap.Count<ulong, ColdAuditLogRow>()));
            return true;
        });

    private void CreateStore(bool encrypted)
    {
        using DatabaseDataSource db = this.Open(encrypted);
        db.ExecuteTransaction(static tx =>
        {
            for (ulong id = 1UL; id <= RowCount; id++)
            {
                tx.Table<ulong, ColdAuditLogRow>().Upsert(Row(id, $"message {id}"));
            }
        });
        _ = db.CreateSnapshot();
    }

    private void CreateDamagedStore(bool encrypted)
    {
        this.CreateStore(encrypted);
        string snapshot = this.SnapshotFile();
        FlipBit(snapshot, encrypted ? 9_000L : 80L);
    }

    private static long FindIndexBlock(string snapshot)
    {
        byte[] magic = "NIDX"u8.ToArray();
        int offset = File.ReadAllBytes(snapshot).AsSpan().IndexOf(magic);
        Assert.True(offset > 0);
        return offset + 20L;
    }

    private DatabaseDataSource Open(bool encrypted, bool verify = false)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseDirectory(_directory)
            .UseTimeProvider(_time)
            .Configure(options =>
            {
                options.VerifyTieredPagesOnOpen = verify;
                options.CheckpointOnDispose = false;
                options.CompressSnapshots = false;
            })
            .RegisterTable<ulong, ColdAuditLogRow>();
        return (encrypted ? builder.UseEncryption(new Bytes32([.. Enumerable.Range(1, Bytes32.Size).Select(static i => (byte)i)])) : builder).Build();
    }

    private string SnapshotFile() => System.IO.Directory.GetFiles(_directory, "snap_*.dat").Single();

    private static void FlipBit(string file, long offset)
    {
        using FileStream stream = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        stream.Position = offset;
        int value = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)(value ^ 1));
    }
}
