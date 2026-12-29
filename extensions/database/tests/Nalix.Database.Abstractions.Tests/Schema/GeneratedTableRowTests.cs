// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Abstractions.Tests.Schema;

[Table("players", IsPublic = true)]
[Index(nameof(ZoneId))]
public partial struct TestPlayerRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Username;

    public uint ZoneId;
    public int Health;
    public Guid SessionToken;
    public byte[] AvatarHash;
}

public sealed class GeneratedTableRowTests
{
    [Fact]
    public void Schema_WithAttributes_GeneratesExpectedMetadata()
    {
        TableSchema schema = TestPlayerRow.Schema;

        Assert.Equal("players", schema.Name);
        Assert.True(schema.IsPublic);
        Assert.False(schema.IsEphemeral);
        Assert.Equal(6, schema.Columns.Count);
        Assert.Equal(0, schema.KeyColumnOrdinal);
        Assert.True(schema.Columns[0].IsKey);
        Assert.True(schema.Columns[0].IsAutoIncrement);
        Assert.Equal(2, schema.Indexes.Count);
    }

    [Fact]
    public void FixedAndWireSerialization_RoundTrip_PreservesAllColumns()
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

        InMemoryRowBlobStore blobs = new();
        byte[] fixedSlot = new byte[TestPlayerRow.FixedRowSize];
        TestPlayerRow.WriteFixed(original, fixedSlot, blobs);
        TestPlayerRow fromFixed = TestPlayerRow.ReadFixed(fixedSlot, blobs);

        Assert.Equal(original.Id, fromFixed.Id);
        Assert.Equal(original.Username, fromFixed.Username);
        Assert.Equal(original.ZoneId, fromFixed.ZoneId);
        Assert.Equal(original.Health, fromFixed.Health);
        Assert.Equal(original.SessionToken, fromFixed.SessionToken);
        Assert.Equal(original.AvatarHash, fromFixed.AvatarHash);

        int wireSize = TestPlayerRow.GetWireByteCount(original);
        byte[] wire = new byte[wireSize];
        int written = TestPlayerRow.SerializeWire(original, wire);
        TestPlayerRow fromWire = TestPlayerRow.DeserializeWire(wire, out int consumed);

        Assert.Equal(wireSize, written);
        Assert.Equal(wireSize, consumed);
        Assert.Equal(original.Id, fromWire.Id);
        Assert.Equal(original.Username, fromWire.Username);
        Assert.Equal(original.ZoneId, fromWire.ZoneId);
        Assert.Equal(original.Health, fromWire.Health);
        Assert.Equal(original.SessionToken, fromWire.SessionToken);
        Assert.Equal(original.AvatarHash, fromWire.AvatarHash);
    }

    private sealed class InMemoryRowBlobStore : IRowBlobWriter, IRowBlobReader
    {
        private readonly List<byte[]> _blobs = [];

        public BlobHandle WriteBlob(ReadOnlySpan<byte> source)
        {
            if (source.IsEmpty)
            {
                return BlobHandle.Empty;
            }

            uint id = (uint)(_blobs.Count + 1);
            _blobs.Add(source.ToArray());
            return new BlobHandle(id, 0, source.Length);
        }

        public BlobHandle WriteString(string? value)
            => string.IsNullOrEmpty(value)
                ? BlobHandle.Empty
                : this.WriteBlob(Encoding.UTF8.GetBytes(value));

        public ReadOnlySpan<byte> ReadBlob(BlobHandle handle)
            => handle.IsEmpty ? ReadOnlySpan<byte>.Empty : _blobs[(int)handle.SegmentId - 1];

        public string ReadString(BlobHandle handle)
            => handle.IsEmpty ? string.Empty : Encoding.UTF8.GetString(this.ReadBlob(handle));
    }
}
