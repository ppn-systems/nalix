// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Security.Cryptography;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

public sealed class DatabaseRescueTests
{
    private const int WalCommitCount = 60;
    private const int SnapshotRowCount = 3000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_BitFlippedMidLog_ReturnsCommitsBeforeDamageAndReportsLoss(bool encrypted)
    {
        using TempDirectory temp = new();
        using (DatabaseDataSource db = Open(temp.Path, encrypted))
        {
            Fill(db, WalCommitCount);
        }

        string log = Directory.GetFiles(temp.Path, "wal_*.seg").Single();
        FlipBit(log, new FileInfo(log).Length / 2);
        string before = HashDirectory(temp.Path);

        _ = Assert.ThrowsAny<DatabaseException>(() => Open(temp.Path, encrypted).Dispose());
        Assert.Equal(before, HashDirectory(temp.Path));

        using (DatabaseRescueResult rescue = OpenRescue(temp.Path, encrypted))
        {
            List<ulong> ids = ReadIds(rescue.DataSource);
            Assert.NotEmpty(ids);
            Assert.True(ids.Count < WalCommitCount);
            Assert.Equal(Enumerable.Range(1, ids.Count).Select(static i => (ulong)i), ids);

            DatabaseRescueReport report = rescue.Report;
            Assert.False(report.IsComplete);
            Assert.Null(report.SnapshotFileName);
            Assert.Equal((ulong)ids.Count, report.RecoveredLsn.Value);
            Assert.Equal(1UL, report.ReplayedFromLsn.Value);
            Assert.Equal((ulong)ids.Count, report.ReplayedToLsn.Value);
            Assert.Equal(ids.Count, report.ReplayedCommitCount);

            DatabaseRescueDamage damage = Assert.Single(report.Damages);
            Assert.Equal(DatabaseRescueDamageKind.Wal, damage.Kind);
            Assert.Equal(Path.GetFileName(log), damage.FileName);
            Assert.True(damage.Offset > 0L);
            Assert.Equal((ulong)ids.Count + 1UL, damage.FirstLostLsn!.Value.Value);
            if (!encrypted)
            {
                Assert.Equal(WalCommitCount - ids.Count, damage.LostCommitCount);
            }
            else
            {
                Assert.True(damage.LostCommitCount is null or > 0L);
            }

            DatabaseRescueTableReport table = report.Tables.Single(static t => t.TableName == "rescue_items");
            Assert.Equal(ids.Count, table.RowCount);

            AssertWritesRejected(rescue.DataSource);
        }

        Assert.Equal(before, HashDirectory(temp.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_BitFlippedNearEndOfOnlySnapshot_ReturnsRowsOfIntactChunksAndReportsDamage(bool encrypted)
    {
        using TempDirectory temp = new();
        using (DatabaseDataSource db = Open(temp.Path, encrypted))
        {
            Fill(db, SnapshotRowCount);
            _ = db.CreateSnapshot();
        }

        string snapshot = Directory.GetFiles(temp.Path, "snap_*.dat").Single();
        FlipBit(snapshot, new FileInfo(snapshot).Length * 9 / 10);
        string before = HashDirectory(temp.Path);

        _ = Assert.ThrowsAny<DatabaseException>(() => Open(temp.Path, encrypted).Dispose());
        Assert.Equal(before, HashDirectory(temp.Path));

        using (DatabaseRescueResult rescue = OpenRescue(temp.Path, encrypted))
        {
            List<ulong> ids = ReadIds(rescue.DataSource);
            Assert.NotEmpty(ids);
            Assert.True(ids.Count < SnapshotRowCount);
            Assert.Equal(Enumerable.Range(1, ids.Count).Select(static i => (ulong)i), ids);

            DatabaseRescueReport report = rescue.Report;
            Assert.False(report.IsComplete);
            Assert.True(report.IsSnapshotPartial);
            Assert.Equal(Path.GetFileName(snapshot), report.SnapshotFileName);
            Assert.Equal((ulong)SnapshotRowCount, report.SnapshotLsn.Value);
            Assert.Equal(0L, report.ReplayedCommitCount);

            DatabaseRescueDamage damage = Assert.Single(report.Damages);
            Assert.Equal(DatabaseRescueDamageKind.Snapshot, damage.Kind);
            Assert.Equal(Path.GetFileName(snapshot), damage.FileName);
            Assert.True(damage.Offset > 0L);
            Assert.True(damage.Length > 0L);

            DatabaseRescueTableReport table = report.Tables.Single(static t => t.TableName == "rescue_items");
            Assert.Equal(SnapshotRowCount, table.SnapshotRowsExpected);
            Assert.Equal(ids.Count, table.SnapshotRowsLoaded);
            Assert.Equal(ids.Count, table.RowCount);

            AssertWritesRejected(rescue.DataSource);
        }

        Assert.Equal(before, HashDirectory(temp.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_HealthyStore_ReturnsAllRowsAndIsComplete(bool encrypted)
    {
        using TempDirectory temp = new();
        using (DatabaseDataSource db = Open(temp.Path, encrypted))
        {
            Fill(db, WalCommitCount);
        }

        string before = HashDirectory(temp.Path);
        using (DatabaseRescueResult rescue = OpenRescue(temp.Path, encrypted))
        {
            Assert.True(rescue.DataSource.IsReadOnly);
            Assert.Equal(encrypted, rescue.DataSource.IsEncrypted);
            Assert.True(rescue.Report.IsComplete);
            Assert.Empty(rescue.Report.Damages);
            Assert.Equal(WalCommitCount, ReadIds(rescue.DataSource).Count);
        }

        Assert.Equal(before, HashDirectory(temp.Path));
    }

    [Fact]
    public void OpenRescue_TornTailOnLastSegment_LeavesTailUntouchedAndReportsNoDamage()
    {
        using TempDirectory temp = new();
        using (DatabaseDataSource db = Open(temp.Path, encrypted: false))
        {
            Fill(db, WalCommitCount);
        }

        string log = Directory.GetFiles(temp.Path, "wal_*.seg").Single();
        using (FileStream stream = File.Open(log, FileMode.Append))
        {
            stream.Write([0x4E, 0x4C, 0x58, 0x43, 0x01, 0x02]);
        }

        string before = HashDirectory(temp.Path);
        using (DatabaseRescueResult rescue = OpenRescue(temp.Path, encrypted: false))
        {
            Assert.Equal(WalCommitCount, ReadIds(rescue.DataSource).Count);
            Assert.True(rescue.Report.IsComplete);
        }

        Assert.Equal(before, HashDirectory(temp.Path));
    }

    [Fact]
    public void OpenRescue_CommitlessTailSegment_ReportsItWithoutDamageOrLostCommitsAndLeavesItOnDisk()
    {
        using TempDirectory temp = new();
        using (DatabaseDataSource db = Open(temp.Path, encrypted: false))
        {
            Fill(db, WalCommitCount);
        }

        string tail = System.IO.Path.Combine(temp.Path, $"wal_{WalCommitCount + 1:D20}.seg");
        File.WriteAllBytes(tail, new byte[64]);
        string before = HashDirectory(temp.Path);

        using (DatabaseRescueResult rescue = OpenRescue(temp.Path, encrypted: false))
        {
            Assert.Equal(WalCommitCount, ReadIds(rescue.DataSource).Count);
            Assert.True(rescue.Report.IsComplete);
            Assert.Empty(rescue.Report.Damages);
            Assert.Equal(System.IO.Path.GetFileName(tail), Assert.Single(rescue.Report.CommitlessTailSegments));
        }

        Assert.True(File.Exists(tail));
        Assert.Equal(before, HashDirectory(temp.Path));
    }

    [Fact]
    public void OpenRescue_WrongEncryptionKey_StillFailsWithoutModifyingFiles()
    {
        using TempDirectory temp = new();
        using (DatabaseDataSource db = Open(temp.Path, encrypted: true))
        {
            Fill(db, 5);
        }

        string before = HashDirectory(temp.Path);
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseDirectory(temp.Path)
            .UseEncryption(CreateKey(0x13))
            .RegisterTable<RescueItem>();

        _ = Assert.Throws<DatabaseEncryptionException>(() => builder.OpenRescue());
        Assert.Equal(before, HashDirectory(temp.Path));
    }

    [Fact]
    public void OpenRescue_MissingDirectory_ThrowsWithoutCreatingIt()
    {
        string missing = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nalix-rescue-missing-" + Guid.NewGuid().ToString("N"));
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder().UseDirectory(missing).RegisterTable<RescueItem>();

        _ = Assert.Throws<DirectoryNotFoundException>(() => builder.OpenRescue());
        Assert.False(Directory.Exists(missing));
    }

    private static void AssertWritesRejected(DatabaseDataSource db)
    {
        Assert.True(db.IsReadOnly);
        _ = Assert.Throws<InvalidOperationException>(() => db.ExecuteTransaction(static tx =>
        {
            tx.Table<ulong, RescueItem>().Upsert(new RescueItem { Id = 999_999UL, Text = "x" });
        }));
        _ = Assert.Throws<InvalidOperationException>(() => db.CreateSnapshot());
        _ = Assert.Throws<InvalidOperationException>(() => db.EvictColdPages());
        _ = Assert.Throws<InvalidOperationException>(() => db.Migrate());
        db.FlushWal();
    }

    private static List<ulong> ReadIds(DatabaseDataSource db)
        => db.Read(static snap =>
        {
            List<ulong> ids = [];
            foreach (RescueItem row in snap.Scan<ulong, RescueItem>())
            {
                ids.Add(row.Id);
            }

            ids.Sort();
            return ids;
        });

    private static DatabaseDataSourceBuilder CreateBuilder(string directory, bool encrypted)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder().UseDirectory(directory).RegisterTable<RescueItem>();
        return encrypted ? builder.UseEncryption(CreateKey(0x42)) : builder;
    }

    private static DatabaseDataSource Open(string directory, bool encrypted) => CreateBuilder(directory, encrypted).Build();

    private static DatabaseRescueResult OpenRescue(string directory, bool encrypted) => CreateBuilder(directory, encrypted).OpenRescue();

    private static void Fill(DatabaseDataSource db, int rows)
    {
        for (int i = 1; i <= rows; i++)
        {
            RescueItem row = new() { Id = (ulong)i, Text = $"row {i} " + new string('x', 60) };
            _ = db.ExecuteTransaction(tx => tx.Table<ulong, RescueItem>().Upsert(row));
        }
    }

    private static void FlipBit(string file, long offset)
    {
        using FileStream stream = File.Open(file, FileMode.Open);
        stream.Position = offset;
        int value = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)(value ^ 1));
    }

    private static string HashDirectory(string directory)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Directory.GetFiles(directory).OrderBy(static f => f, StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(System.IO.Path.GetFileName(file)));
            hash.AppendData(File.ReadAllBytes(file));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static Bytes32 CreateKey(byte seed)
    {
        Span<byte> raw = stackalloc byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = unchecked((byte)(seed + (i * 17) + 1));
        }

        return new Bytes32(raw);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory() => this.Path = Directory.CreateTempSubdirectory("nalix-rescue-").FullName;

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(this.Path, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }
}