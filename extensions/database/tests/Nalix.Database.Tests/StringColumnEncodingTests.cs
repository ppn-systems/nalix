// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests;

public sealed class StringColumnEncodingTests
{
    [Fact]
    public void Insert_StringKeyWithLoneSurrogate_ThrowsAndLeavesDatabaseConsistentAcrossReopen()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_lone_surrogate_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = OpenStringKeyDb(dir))
            {
                _ = db.ExecuteTransaction(static tx =>
                    _ = tx.Table<string, StringKeyRow>().Insert(new StringKeyRow { Key = "k", Value = 1 }));

                _ = Assert.ThrowsAny<ArgumentException>(() => db.ExecuteTransaction(static tx =>
                    _ = tx.Table<string, StringKeyRow>().Insert(new StringKeyRow { Key = "k\uD800", Value = 2 })));
                _ = Assert.ThrowsAny<ArgumentException>(() => db.ExecuteTransaction(static tx =>
                    _ = tx.Table<string, StringKeyRow>().Insert(new StringKeyRow { Key = "k\uDC00", Value = 3 })));

                db.Read(static snap => Assert.Equal(1, snap.Count<string, StringKeyRow>()));

                _ = db.ExecuteTransaction(static tx =>
                    _ = tx.Table<string, StringKeyRow>().Insert(new StringKeyRow { Key = "k\uD83D\uDE00", Value = 4 }));
                db.Read(static snap => Assert.Equal(2, snap.Count<string, StringKeyRow>()));
            }

            using DatabaseDataSource reopened = OpenStringKeyDb(dir);
            reopened.Read(static snap =>
            {
                Assert.Equal(2, snap.Count<string, StringKeyRow>());
                Assert.True(snap.TryFindByKey<string, StringKeyRow>("k", out StringKeyRow plain));
                Assert.Equal(1, plain.Value);
                Assert.True(snap.TryFindByKey<string, StringKeyRow>("k\uD83D\uDE00", out StringKeyRow emoji));
                Assert.Equal(4, emoji.Value);
            });
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Update_StringColumnWithLoneSurrogate_ThrowsAndKeepsPreviousValueAcrossReopen()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_lone_surrogate_upd_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = OpenIssueMsgDb(dir))
            {
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "before" }));

                _ = Assert.ThrowsAny<ArgumentException>(() => db.ExecuteTransaction(static tx =>
                    _ = tx.Update(new IssueMsg { Id = 1UL, Body = "bad\uDFFF" })));

                db.Read(static snap =>
                {
                    Assert.True(snap.TryFindByKey<ulong, IssueMsg>(1UL, out IssueMsg row));
                    Assert.Equal("before", row.Body);
                });

                _ = db.ExecuteTransaction(static tx => _ = tx.Update(new IssueMsg { Id = 1UL, Body = "after" }));
            }

            using DatabaseDataSource reopened = OpenIssueMsgDb(dir);
            reopened.Read(static snap =>
            {
                Assert.True(snap.TryFindByKey<ulong, IssueMsg>(1UL, out IssueMsg row));
                Assert.Equal("after", row.Body);
            });
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Read_StringColumnWithInvalidUtf8_ThrowsCorruption()
    {
        byte[] buffer = new byte[64];
        DataWriter writer = new(buffer);
        writer.Write(2);
        writer.Write((ReadOnlySpan<byte>)[0xC3, 0x28]);
        writer.Write(7);
        int written = writer.WrittenCount;

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(buffer.AsSpan(0, written));
            _ = StringKeyRow.Read(ref reader);
        });
    }

    private static DatabaseDataSource OpenStringKeyDb(string dir)
        => new DatabaseDataSourceBuilder()
            .UseDirectory(dir)
            .RegisterTable<string, StringKeyRow>()
            .Build();

    private static DatabaseDataSource OpenIssueMsgDb(string dir)
        => new DatabaseDataSourceBuilder()
            .UseDirectory(dir)
            .RegisterTable<IssueMsg>()
            .Build();

    private static void DeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
