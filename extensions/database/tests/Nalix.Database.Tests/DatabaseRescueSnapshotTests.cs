// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

/// <summary>Covers how much of a damaged store a rescue open reaches when the damage is not at the end.</summary>
public sealed class DatabaseRescueSnapshotTests
{
    private const int Rows = 3000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_StartOfSnapshotWiped_ReturnsRowsBehindIt(bool encrypted)
    {
        using InMemoryStorageDevice files = new();
        string snapshot = Seed(files, encrypted);

        // The wiped part also covers the header of an encrypted file.
        Wipe(files, snapshot, 0L, 4096);

        using DatabaseRescueResult rescue = CreateBuilder(files, encrypted).OpenRescue();
        (List<ulong> plain, List<ulong> tiered) = ReadIds(rescue.DataSource);
        Assert.InRange(plain.Count, Rows / 2, Rows - 1);
        Assert.InRange(tiered.Count, Rows / 2, Rows);
        Assert.False(rescue.Report.IsComplete);
        Assert.Equal((ulong)Rows, rescue.Report.RecoveredLsn.Value);
        Assert.Contains(rescue.Report.Damages, damage => damage.FileName == snapshot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_BitFlippedAnywhereInSnapshot_ReturnsAllButTheDamagedPart(bool encrypted)
    {
        using InMemoryStorageDevice files = new();
        string snapshot = Seed(files, encrypted);
        byte[] intact = Read(files, snapshot);
        for (int i = 0; i <= 40; i++)
        {
            Write(files, snapshot, intact);
            files.CorruptFileByte(snapshot, (intact.Length - 1L) * i / 40L, 0x01);

            using DatabaseRescueResult rescue = CreateBuilder(files, encrypted).OpenRescue();
            (List<ulong> plain, List<ulong> tiered) = ReadIds(rescue.DataSource);
            Assert.True(plain.Count + tiered.Count >= Rows, $"Only {plain.Count} and {tiered.Count} rows with damage at {i}/40.");
            Assert.True(!rescue.Report.IsComplete || plain.Count + tiered.Count == 2 * Rows);
        }
    }

    [Fact]
    public void Open_HeaderOfEncryptedSnapshotDamaged_ReturnsEveryRow()
    {
        using InMemoryStorageDevice files = new();
        string snapshot = Seed(files, encrypted: true);
        byte[] intact = Read(files, snapshot);
        for (int offset = 0; offset < 128; offset += 3)
        {
            Write(files, snapshot, intact);
            files.CorruptFileByte(snapshot, offset, 0x01);

            using DatabaseDataSource db = CreateBuilder(files, encrypted: true).Build();
            (List<ulong> plain, List<ulong> tiered) = ReadIds(db);
            Assert.Equal(WalTestStore.Ids(Rows), plain);
            Assert.Equal(WalTestStore.Ids(Rows), tiered);
        }
    }

    [Fact]
    public void Open_SnapshotWithoutDirectory_ReadsItAndRescuesRowsBeforeDamage()
    {
        using InMemoryStorageDevice files = new();
        string snapshot = Seed(files, encrypted: false);
        byte[] bytes = Read(files, snapshot);
        int directoryLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 16, 4)) + 16;
        bytes = bytes[..^directoryLength];
        Write(files, snapshot, bytes);
        using (DatabaseDataSource db = CreateBuilder(files, encrypted: false).Build())
        {
            Assert.Equal(Rows, ReadIds(db).Plain.Count);
        }

        files.CorruptFileByte(snapshot, 100_000L, 0x01);
        _ = Assert.ThrowsAny<DatabaseException>(() => CreateBuilder(files, encrypted: false).Build().Dispose());
        using DatabaseRescueResult rescue = CreateBuilder(files, encrypted: false).OpenRescue();
        List<ulong> plain = ReadIds(rescue.DataSource).Plain;
        Assert.InRange(plain.Count, 1, Rows - 1);
        Assert.Equal(WalTestStore.Ids((ulong)plain.Count), plain);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_LogDamagedInTheMiddle_AppliesLaterCommitsOnlyOnRequest(bool encrypted)
    {
        using WalTestStore store = new(encrypted);
        using (DatabaseDataSource db = store.Open())
        {
            WalTestStore.Insert(db, 1UL, 200UL);
            _ = db.ExecuteTransaction(static tx => tx.Table<ulong, IssueMsg>().Delete(1UL), out _);
        }

        string[] logs = store.LogFiles;
        Assert.True(logs.Length >= 4);
        store.FlipBit(logs[1], store.Read(logs[1]).Length / 2);

        List<ulong> before;
        using (DatabaseRescueResult rescue = store.OpenRescue())
        {
            before = WalTestStore.ReadIds(rescue.DataSource);
            Assert.Equal(WalTestStore.Ids((ulong)before.Count), before);
            Assert.Equal(0L, rescue.Report.CommitsAppliedBehindDamage);
        }

        using DatabaseRescueResult all = store.OpenRescue(new DatabaseRescueOptions { IncludeCommitsBehindDamage = true });
        List<ulong> ids = WalTestStore.ReadIds(all.DataSource);
        Assert.DoesNotContain(1UL, ids);
        Assert.Contains(200UL, ids);
        Assert.Equal(before.Count + all.Report.CommitsAppliedBehindDamage - 2L, ids.Count);
        Assert.InRange(ids.Count, 150, 199);
        Assert.Equal((ulong)before.Count, all.Report.RecoveredLsn.Value);
        Assert.False(all.Report.IsComplete);
    }

    [Fact]
    public void OpenRescue_LaterCommitNeedsALostOne_LeavesOutTheConflictingRow()
    {
        using InMemoryStorageDevice files = new();
        using (DatabaseDataSource db = CreateBuilder(files, encrypted: false).Build())
        {
            Put(db, 1UL, "a");
            string first = files.ListFiles().Single(static name => name.EndsWith(".seg", StringComparison.Ordinal));
            long start = Read(files, first).Length;
            _ = db.ExecuteTransaction(static tx => tx.Table<ulong, UniqueCodeRow>().Delete(1UL), out _);
            long end = Read(files, first).Length;
            Put(db, 2UL, "a");
            Put(db, 3UL, "b");
            files.CorruptFileByte(first, (start + end) / 2L, 0x01);
        }

        using DatabaseRescueResult rescue = CreateBuilder(files, encrypted: false)
            .OpenRescue(new DatabaseRescueOptions { IncludeCommitsBehindDamage = true });
        List<ulong> ids = rescue.DataSource.Read(static snap =>
        {
            List<ulong> found = [];
            foreach (UniqueCodeRow row in snap.Scan<ulong, UniqueCodeRow>())
            {
                found.Add(row.Id);
            }

            return found;
        });
        ids.Sort();
        Assert.Equal([1UL, 3UL], ids);
        Assert.Equal(2L, rescue.Report.CommitsAppliedBehindDamage);
        Assert.Equal(1L, rescue.Report.RowsSkippedBehindDamage);
    }

    private static void Put(DatabaseDataSource db, ulong id, string code)
        => _ = db.ExecuteTransaction((id, code), static (tx, row) =>
        {
            _ = tx.Insert(new UniqueCodeRow { Id = row.id, Code = row.code });
        });

    private static DatabaseDataSourceBuilder CreateBuilder(InMemoryStorageDevice files, bool encrypted)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .Configure(static options =>
            {
                options.PageSlotCapacity = 64;
                options.CompressSnapshots = false;
            })
            .UseStorageDevice(files)
            .RegisterTable<ulong, RescueItem>()
            .RegisterTable<ulong, RegTieredLogRow>()
            .RegisterTable<ulong, UniqueCodeRow>();
        return encrypted ? builder.UseEncryption(WalTestStore.CreateKey(0x42)) : builder;
    }

    private static string Seed(InMemoryStorageDevice files, bool encrypted)
    {
        using DatabaseDataSource db = CreateBuilder(files, encrypted).Build();
        for (ulong id = 1UL; id <= Rows; id++)
        {
            _ = db.ExecuteTransaction(id, static (tx, key) =>
            {
                _ = tx.Insert(new RescueItem { Id = key, Text = TextOf(key) });
                _ = tx.Insert(new RegTieredLogRow { Payload = TextOf(key) });
            });
        }

        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        return files.ListFiles().Single(static name => name.EndsWith(".dat", StringComparison.Ordinal));
    }

    private static string TextOf(ulong id) => $"row {id} " + new string('x', 100);

    private static (List<ulong> Plain, List<ulong> Tiered) ReadIds(DatabaseDataSource db)
        => db.Read(static snap =>
        {
            List<ulong> plain = [];
            List<ulong> tiered = [];
            foreach (RescueItem row in snap.Scan<ulong, RescueItem>())
            {
                Assert.Equal(TextOf(row.Id), row.Text);
                plain.Add(row.Id);
            }

            foreach (RegTieredLogRow row in snap.Scan<ulong, RegTieredLogRow>())
            {
                Assert.Equal(TextOf(row.Id), row.Payload);
                tiered.Add(row.Id);
            }

            plain.Sort();
            tiered.Sort();
            Assert.Equal(plain.Count, plain.Distinct().Count());
            Assert.Equal(tiered.Count, tiered.Distinct().Count());
            return (plain, tiered);
        });

    private static byte[] Read(InMemoryStorageDevice files, string name)
    {
        using IStorageFile file = files.OpenFile(name, writable: false);
        byte[] bytes = new byte[file.Length];
        _ = file.ReadAt(0L, bytes);
        return bytes;
    }

    private static void Write(InMemoryStorageDevice files, string name, ReadOnlySpan<byte> bytes)
    {
        using IStorageFile file = files.OpenFile(name, writable: true, truncate: true);
        file.WriteAt(0L, bytes);
    }

    private static void Wipe(InMemoryStorageDevice files, string name, long offset, int length)
    {
        using IStorageFile file = files.OpenFile(name, writable: true);
        file.WriteAt(offset, new byte[length]);
    }
}
