// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

/// <summary>
/// What a rescue open returns and reports for each kind of damage in the log.
/// </summary>
public sealed class DatabaseRescueDamageTests
{
    [Theory]
    [InlineData(false, 20, false)]
    [InlineData(false, 60, true)]
    [InlineData(true, 20, false)]
    [InlineData(true, 95, true)]
    [InlineData(true, 95, false)]
    [InlineData(true, 200, true)]
    public void OpenRescue_WhenTheNewestSegmentWasNeverFinished_ReturnsEveryCommitAndNoDamage(bool encrypted, int length, bool zeros)
    {
        using WalTestStore store = CreateStore(encrypted, 60UL);
        string newest = WalTestStore.SegmentName(61UL);
        store.Write(newest, zeros ? new byte[length] : store.Read(WalTestStore.SegmentName(1UL)).AsSpan(0, length));

        using DatabaseRescueResult rescue = store.OpenRescue();
        Assert.Equal(WalTestStore.Ids(60UL), WalTestStore.ReadIds(rescue.DataSource));
        Assert.True(rescue.Report.IsComplete);
        Assert.Equal(newest, Assert.Single(rescue.Report.CommitlessTailSegments));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_WhenTheSnapshotCoversTheDamage_ReturnsEveryCommitAndNoDamage(bool encrypted)
    {
        using WalTestStore store = new(encrypted);
        using (DatabaseDataSource db = store.Open())
        {
            WalTestStore.Insert(db, 1UL, 70UL);
            _ = db.CreateSnapshot(pruneWalSegments: false);
            WalTestStore.Insert(db, 71UL, 100UL);
        }

        foreach (string log in store.LogFiles.Take(2))
        {
            store.FlipBit(log, store.Read(log).Length / 2);
        }

        using DatabaseRescueResult rescue = store.OpenRescue();
        Assert.Equal(WalTestStore.Ids(100UL), WalTestStore.ReadIds(rescue.DataSource));
        Assert.True(rescue.Report.IsComplete);
        Assert.Equal(100UL, rescue.Report.RecoveredLsn.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_WhenACommitIsDamaged_ReportsExactlyTheCommitsThatAreMissing(bool encrypted)
    {
        using WalTestStore store = CreateStore(encrypted, 100UL);
        string[] logs = store.LogFiles;
        Assert.True(logs.Length >= 3);
        store.FlipBit(logs[1], store.Read(logs[1]).Length / 2);

        using DatabaseRescueResult rescue = store.OpenRescue();
        List<ulong> ids = WalTestStore.ReadIds(rescue.DataSource);
        Assert.Equal(WalTestStore.Ids((ulong)ids.Count), ids);

        DatabaseRescueDamage damage = Assert.Single(rescue.Report.Damages);
        Assert.Equal(logs[1], damage.FileName);
        Assert.Equal((ulong)ids.Count + 1UL, damage.FirstLostLsn!.Value.Value);
        Assert.Equal(100L - ids.Count, damage.LostCommitCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_WhenTheLastCommitOfTheLogIsUnreadable_ReportsTheNumberAsUnknown(bool encrypted)
    {
        using WalTestStore store = CreateStore(encrypted, 100UL);
        string[] logs = store.LogFiles;
        store.FlipBit(logs[1], store.Read(logs[1]).Length / 2);
        store.FlipBit(logs[^1], store.Read(logs[^1]).Length - 1);

        using DatabaseRescueResult rescue = store.OpenRescue();
        DatabaseRescueDamage damage = Assert.Single(rescue.Report.Damages);
        Assert.NotNull(damage.FirstLostLsn);
        Assert.Null(damage.LostCommitCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_WhenTheLastWriteWasTorn_ReportsNoDamageLikeANormalOpen(bool encrypted)
    {
        using WalTestStore store = CreateStore(encrypted, 5UL);
        string log = Assert.Single(store.LogFiles);
        byte[] bytes = store.Read(log);
        store.Write(log, bytes.AsSpan(0, bytes.Length - 20));

        using (DatabaseRescueResult rescue = store.OpenRescue())
        {
            Assert.Equal(WalTestStore.Ids(4UL), WalTestStore.ReadIds(rescue.DataSource));
            Assert.True(rescue.Report.IsComplete);
        }

        using DatabaseDataSource db = store.Open();
        Assert.Equal(WalTestStore.Ids(4UL), WalTestStore.ReadIds(db));
    }

    [Fact]
    public void OpenRescue_WhenTheNewestSegmentCannotBeDecrypted_DoesNotInventALostCommit()
    {
        using WalTestStore store = CreateStore(encrypted: true, 100UL);
        string newest = store.LogFiles[^1];
        store.FlipBit(newest, 0L);
        store.FlipBit(newest, 96L);
        ulong firstOfNewest = ulong.Parse(newest.AsSpan(4, 20), System.Globalization.CultureInfo.InvariantCulture);

        _ = Assert.ThrowsAny<DatabaseException>(() => store.Open().Dispose());
        using DatabaseRescueResult rescue = store.OpenRescue();
        Assert.Equal(WalTestStore.Ids(firstOfNewest - 1UL), WalTestStore.ReadIds(rescue.DataSource));
        DatabaseRescueDamage damage = Assert.Single(rescue.Report.Damages);
        Assert.Equal(newest, damage.FileName);
        Assert.Null(damage.FirstLostLsn);
        Assert.Null(damage.LostCommitCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void OpenRescue_AfterACutWhileFilesAreReencrypted_ReturnsWhatANormalOpenReturns(int movesBeforeCut)
    {
        using WalTestStore store = new(encrypted: true);
        DatabaseDataSource db = store.Open();
        WalTestStore.Insert(db, 1UL, 40UL);
        _ = db.CreateSnapshot(pruneWalSegments: false);
        WalTestStore.Insert(db, 41UL, 60UL);

        // The first two moves put the copy of the vault and the vault in place.
        store.Device.RemainingMoves = movesBeforeCut + 2;
        _ = Assert.ThrowsAny<Exception>(() => db.RotateEncryptionKey(WalTestStore.CreateKey(0x42), reencryptFiles: true));
        using WalTestStore cut = store.Clone();
        store.Device.RemainingMoves = null;
        db.Dispose();
        Assert.Contains(cut.Files, static name => name.EndsWith(".encmig.tmp", StringComparison.Ordinal));
        string[] before = cut.Files;

        using (DatabaseRescueResult rescue = cut.OpenRescue())
        {
            Assert.Equal(WalTestStore.Ids(60UL), WalTestStore.ReadIds(rescue.DataSource));
            Assert.True(rescue.Report.IsComplete);
        }

        Assert.Equal(before, cut.Files);
        using DatabaseDataSource reopened = cut.Open();
        Assert.Equal(WalTestStore.Ids(60UL), WalTestStore.ReadIds(reopened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_WhenABitAnywhereInTheHeadOfAFileIsFlipped_ReportsInsteadOfThrowing(bool encrypted)
    {
        using WalTestStore seed = new(encrypted);
        using (DatabaseDataSource db = seed.Open())
        {
            WalTestStore.Insert(db, 1UL, 20UL);
            _ = db.CreateSnapshot(pruneWalSegments: false);
            WalTestStore.Insert(db, 21UL, 60UL);
        }

        foreach (string name in seed.Files.Where(static name => !name.StartsWith("db.vault", StringComparison.Ordinal)))
        {
            int length = Math.Min(260, seed.Read(name).Length);
            for (int offset = 0; offset < length; offset++)
            {
                using WalTestStore store = seed.Clone();
                store.FlipBit(name, offset);

                using DatabaseRescueResult rescue = store.OpenRescue();
                Assert.True(rescue.Report.IsComplete
                    ? WalTestStore.ReadIds(rescue.DataSource).Count == 60
                    : rescue.Report.Damages.Count > 0);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenRescue_WhenTheStartOfAFileIsWiped_ReportsInsteadOfThrowing(bool encrypted)
    {
        using WalTestStore seed = CreateStore(encrypted, 60UL);
        using (DatabaseDataSource db = seed.Open())
        {
            _ = db.CreateSnapshot(pruneWalSegments: false);
        }

        foreach (string name in seed.Files.Where(static name => !name.StartsWith("db.vault", StringComparison.Ordinal)))
        {
            using WalTestStore store = seed.Clone();
            byte[] bytes = store.Read(name);
            bytes.AsSpan(4, Math.Min(508, bytes.Length - 4)).Clear();
            store.Write(name, bytes);

            using DatabaseRescueResult rescue = store.OpenRescue();
            Assert.True(rescue.Report.Damages.Count > 0 || WalTestStore.ReadIds(rescue.DataSource).Count == 60);
        }
    }

    private static WalTestStore CreateStore(bool encrypted, ulong commits)
    {
        WalTestStore store = new(encrypted);
        using DatabaseDataSource db = store.Open();
        WalTestStore.Insert(db, 1UL, commits);
        return store;
    }
}
