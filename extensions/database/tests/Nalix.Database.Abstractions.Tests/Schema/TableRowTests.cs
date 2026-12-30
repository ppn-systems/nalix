// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class TableRowTests
{
    [Fact]
    public void Schema_WithAttributes_GeneratesExpectedMetadata()
    {
        TableSchema schema = TestPlayerRow.Schema;

        Assert.Equal("players", schema.Name);
        Assert.False(schema.IsEphemeral);
        Assert.Equal(6, schema.Columns.Count);
        Assert.Equal(0, schema.KeyColumnOrdinal);
        Assert.True(schema.Columns[0].IsKey);
        Assert.True(schema.Columns[0].IsAutoIncrement);
        Assert.Equal(2, schema.Indexes.Count);
    }

    [Fact]
    public void Write_WithDataReaderRoundTrip_PreservesColumnsAndNulls()
    {
        Guid token = Guid.NewGuid();
        byte[] hash = [1, 2, 3, 4];
        TestPlayerRow original = new()
        {
            Id = 99UL,
            Username = "alice",
            ZoneId = 7U,
            Health = 100,
            SessionToken = token,
            AvatarHash = hash
        };

        int size = TestPlayerRow.GetSerializedSize(in original);
        byte[] buffer = new byte[size];
        DataWriter writer = new(buffer);
        try
        {
            TestPlayerRow.Write(ref writer, in original);
            Assert.Equal(size, writer.WrittenCount);
        }
        finally
        {
            writer.Dispose();
        }

        DataReader reader = new(buffer);
        TestPlayerRow decoded = TestPlayerRow.Read(ref reader);
        Assert.Equal(size, reader.BytesRead);
        Assert.Equal(original.Id, decoded.Id);
        Assert.Equal(original.Username, decoded.Username);
        Assert.Equal(original.ZoneId, decoded.ZoneId);
        Assert.Equal(original.Health, decoded.Health);
        Assert.Equal(original.SessionToken, decoded.SessionToken);
        Assert.Equal(original.AvatarHash, decoded.AvatarHash);

        TestPlayerRow withNulls = new()
        {
            Id = 100UL,
            Username = null!,
            ZoneId = 1U,
            Health = 50,
            SessionToken = Guid.Empty,
            AvatarHash = null!
        };

        int nullSize = TestPlayerRow.GetSerializedSize(in withNulls);
        byte[] nullBuffer = new byte[nullSize];
        DataWriter nullWriter = new(nullBuffer);
        try
        {
            TestPlayerRow.Write(ref nullWriter, in withNulls);
        }
        finally
        {
            nullWriter.Dispose();
        }

        DataReader nullReader = new(nullBuffer);
        TestPlayerRow decodedNulls = TestPlayerRow.Read(ref nullReader);
        Assert.Null(decodedNulls.Username);
        Assert.Null(decodedNulls.AvatarHash);
    }

    [Fact]
    public void CreateIndexes_WithUniqueAndNullValues_MaintainsZeroBoxingLookups()
    {
        ITableIndex<TestPlayerRow>[] indexes = TestPlayerRow.CreateIndexes();
        Assert.Equal(2, indexes.Length);

        TableIndex<TestPlayerRow, string> usernameIdx = Assert.IsType<TableIndex<TestPlayerRow, string>>(indexes[0]);
        TableIndex<TestPlayerRow, uint> zoneIdx = Assert.IsType<TableIndex<TestPlayerRow, uint>>(indexes[1]);

        TestPlayerRow r1 = new() { Id = 1UL, Username = null!, ZoneId = 7U };
        TestPlayerRow r2 = new() { Id = 2UL, Username = "bob", ZoneId = 7U };
        RowAddress a1 = new(0U, 0, 1);
        RowAddress a2 = new(0U, 1, 1);

        usernameIdx.ValidateInsert(in r1);
        usernameIdx.Insert(a1, in r1);
        zoneIdx.Insert(a1, in r1);

        _ = Assert.Throws<DuplicateKeyException>(() => usernameIdx.ValidateInsert(in r1));

        usernameIdx.Insert(a2, in r2);
        zoneIdx.Insert(a2, in r2);

        Assert.True(usernameIdx.TryFindUnique(null!, out RowAddress foundNull));
        Assert.Equal(a1, foundNull);
        Assert.True(usernameIdx.TryFindUnique("bob", out RowAddress foundBob));
        Assert.Equal(a2, foundBob);

        Span<RowAddress> zoneMatches = stackalloc RowAddress[4];
        int matchCount = zoneIdx.CopyMatches(7U, zoneMatches);
        Assert.Equal(2, matchCount);
    }
}
