// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Codec.Extensions;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class DiskIndexStoreEdgeCaseTests
{
    private readonly struct ScoreRow
    {
        public int Score { get; init; }
    }

    private readonly struct NameRow
    {
        public string? Name { get; init; }
    }

    private readonly struct BytesRow
    {
        public byte[]? Data { get; init; }
    }

    private sealed class InMemoryBlockStore : IDiskBlockReader, IDiskIndexWriter
    {
        private readonly List<byte[]> _blocks = [];
        private readonly List<byte[]> _directories = [];
        private long _reportedCacheBytes;

        public long CacheBudgetBytes => 4096L;

        public bool Compress => true;

        public long ReportedCacheBytes => Volatile.Read(ref _reportedCacheBytes);

        public int BlockReads { get; private set; }

        public byte[] LastDirectory => _directories[^1];

        public long AppendBlock(ReadOnlySpan<byte> payload, out uint hash)
        {
            hash = ComputeChecksum(payload);
            int id = _blocks.Count;
            _blocks.Add(payload.ToArray());
            return id;
        }

        public void WriteDirectoryBytes(ReadOnlySpan<byte> directory)
            => _directories.Add(directory.ToArray());

        public byte[] RentBlock(long offset, int length, uint expectedHash)
        {
            this.BlockReads++;
            byte[] block = _blocks[(int)offset];
            if (block.Length != length || ComputeChecksum(block) != expectedHash)
            {
                throw new DatabaseCorruptionException("Block checksum mismatch.");
            }

            byte[] rented = BufferLease.ByteArrayPool.Rent(length);
            block.CopyTo(rented, 0);
            return rented;
        }

        public void VerifyBlock(long offset, int length, uint expectedHash)
        {
            byte[] block = _blocks[(int)offset];
            if (block.Length != length || ComputeChecksum(block) != expectedHash)
            {
                throw new DatabaseCorruptionException("Block checksum mismatch.");
            }
        }

        private static uint ComputeChecksum(ReadOnlySpan<byte> data)
        {
            uint hash = 2166136261U;
            for (int i = 0; i < data.Length; i++)
            {
                hash = (hash ^ data[i]) * 16777619U;
            }

            return hash;
        }

        public void ReportCacheBytes(long deltaBytes)
            => _ = Interlocked.Add(ref _reportedCacheBytes, deltaBytes);
    }

    private sealed class ArrayDirectoryReader : IDiskIndexReader
    {
        private readonly byte[] _stream;
        private int _pos;

        public ArrayDirectoryReader(byte[] payload)
        {
            _stream = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(_stream.AsSpan(0, 4), payload.Length);
            payload.CopyTo(_stream, 4);
        }

        public void ReadDirectoryBytes(Span<byte> destination)
        {
            _stream.AsSpan(_pos, destination.Length).CopyTo(destination);
            _pos += destination.Length;
        }
    }

    private static KeyCodec<int> CreateIntCodec() => new(
        static (in int _) => sizeof(int),
        static (ref DataWriter w, in int v) => w.Write(v),
        static (ref DataReader r) => r.ReadInt32());

    private static KeyCodec<double> CreateDoubleCodec() => new(
        static (in double _) => sizeof(double),
        static (ref DataWriter w, in double v) => w.Write(v),
        static (ref DataReader r) => r.ReadDouble());

    private static KeyCodec<double?> CreateNullableDoubleCodec() => new(
        static (in double? v) => v.HasValue ? 9 : 1,
        static (ref DataWriter w, in double? v) =>
        {
            if (!v.HasValue)
            {
                w.Write((byte)0);
            }
            else
            {
                w.Write((byte)1);
                w.Write(v.Value);
            }
        },
        static (ref DataReader r) => r.ReadByte() == 0 ? null : r.ReadDouble());

    private static KeyCodec<float?> CreateNullableFloatCodec() => new(
        static (in float? v) => v.HasValue ? 5 : 1,
        static (ref DataWriter w, in float? v) =>
        {
            if (!v.HasValue)
            {
                w.Write((byte)0);
            }
            else
            {
                w.Write((byte)1);
                w.Write(v.Value);
            }
        },
        static (ref DataReader r) => r.ReadByte() == 0 ? null : r.ReadSingle());

    private static KeyCodec<decimal?> CreateNullableDecimalCodec() => new(
        static (in decimal? v) => v.HasValue ? 17 : 1,
        static (ref DataWriter w, in decimal? v) =>
        {
            if (!v.HasValue)
            {
                w.Write((byte)0);
            }
            else
            {
                w.Write((byte)1);
                Span<int> bits = stackalloc int[4];
                _ = decimal.GetBits(v.Value, bits);
                for (int i = 0; i < 4; i++)
                {
                    w.Write(bits[i]);
                }
            }
        },
        static (ref DataReader r) =>
        {
            if (r.ReadByte() == 0)
            {
                return null;
            }

            Span<int> bits = stackalloc int[4];
            for (int i = 0; i < 4; i++)
            {
                bits[i] = r.ReadInt32();
            }

            return new decimal(bits);
        });

    private static KeyCodec<byte[]> CreateBytesCodec() => new(
        static (in byte[] v) => 4 + (v is null ? 0 : v.Length),
        static (ref DataWriter w, in byte[] v) =>
        {
            if (v is null)
            {
                w.Write(-1);
            }
            else
            {
                w.Write(v.Length);
                w.Write(v.AsSpan());
            }
        },
        static (ref DataReader r) =>
        {
            int len = r.ReadInt32();
            if (len < 0)
            {
                return null!;
            }

            byte[] result = new byte[len];
            for (int i = 0; i < len; i++)
            {
                result[i] = r.ReadByte();
            }

            return result;
        });

    [Fact]
    public void Update_WhenDiskAndOverlayShareNonUniqueOrderedKey_PreservesOverlayRow()
    {
        IndexSchema schema = new(new IndexId(101U), "score_idx", [0], isUnique: false, isOrdered: true);
        OrderedTableIndex<ScoreRow, int> index = new(schema, static (in ScoreRow r) => r.Score, keyCodec: CreateIntCodec());
        InMemoryBlockStore store = new();

        RowAddress addr1 = new(0U, 1, 1);
        RowAddress addr2 = new(0U, 2, 1);
        ScoreRow row1Old = new() { Score = 10 };
        ScoreRow row1New = new() { Score = 15 };
        ScoreRow row2 = new() { Score = 10 };

        // Row 1 flushed to disk at Score = 10.
        index.Insert(addr1, in row1Old);
        DiskIndexPendingHandle pending = index.WriteDiskSnapshot(store);
        index.AdoptDiskSnapshot(store, pending);

        // Row 2 inserted into memory overlay at the same Score = 10 (Count == 1 in overlay bucket).
        index.Insert(addr2, in row2);

        // Updating disk-resident Row 1 from 10 -> 15 must NOT overwrite Row 2's overlay key.
        index.Update(addr1, in row1Old, in row1New);

        List<RowAddress> at10 = [];
        IndexAddressCursor cur10 = index.Seek(10);
        while (cur10.TryGetNext(out RowAddress a))
        {
            at10.Add(a);
        }

        List<RowAddress> at15 = [];
        IndexAddressCursor cur15 = index.Seek(15);
        while (cur15.TryGetNext(out RowAddress a))
        {
            at15.Add(a);
        }

        Assert.Equal([addr2], at10);
        Assert.Equal([addr1], at15);

        // Removing Row 2 afterwards must leave Score = 10 empty and Score = 15 intact.
        index.Remove(addr2, in row2);
        Assert.False(index.Seek(10).TryGetNext(out _));
        Assert.True(index.Seek(15).TryGetNext(out RowAddress remaining));
        Assert.Equal(addr1, remaining);
    }

    [Fact]
    public void ValidateUpdate_WhenUniqueOrderedKeyCollidesWithDisk_ThrowsDuplicateKeyException()
    {
        IndexSchema schema = new(new IndexId(102U), "unique_score_idx", [0], isUnique: true, isOrdered: true);
        OrderedTableIndex<ScoreRow, int> index = new(schema, static (in ScoreRow r) => r.Score, keyCodec: CreateIntCodec());
        InMemoryBlockStore store = new();

        RowAddress addrDisk = new(0U, 1, 1);
        RowAddress addrOverlay = new(0U, 2, 1);
        ScoreRow diskRow = new() { Score = 15 };
        ScoreRow overlayOld = new() { Score = 10 };
        ScoreRow overlayCollide = new() { Score = 15 };

        index.Insert(addrDisk, in diskRow);
        DiskIndexPendingHandle pending = index.WriteDiskSnapshot(store);
        index.AdoptDiskSnapshot(store, pending);

        index.Insert(addrOverlay, in overlayOld);

        // Validating overlay row (10 -> 15) must detect disk duplicate 15 and keep old key 10 intact.
        _ = Assert.Throws<DuplicateKeyException>(() => index.ValidateUpdate(in overlayOld, in overlayCollide));
        Assert.True(index.TryFindUnique(10, out RowAddress foundOld));
        Assert.Equal(addrOverlay, foundOld);
        Assert.True(index.TryFindUnique(15, out RowAddress foundDisk));
        Assert.Equal(addrDisk, foundDisk);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InsertUpdateRemove_WhenKeysAreOnDisk_ReadNoBlocks(bool ordered)
    {
        IndexSchema schema = new(new IndexId(103U), "unique_score_idx", [0], isUnique: true, isOrdered: ordered);
        TableIndex<ScoreRow, int>? hash = ordered ? null : new(schema, static (in ScoreRow r) => r.Score, keyCodec: CreateIntCodec());
        OrderedTableIndex<ScoreRow, int>? tree = ordered ? new(schema, static (in ScoreRow r) => r.Score, keyCodec: CreateIntCodec()) : null;
        ITableIndex<ScoreRow> index = (ITableIndex<ScoreRow>?)hash ?? tree!;
        InMemoryBlockStore store = new();
        RowAddress address = new(0U, 1, 1);
        ScoreRow first = new() { Score = 15 };
        ScoreRow second = new() { Score = 16 };

        index.Insert(address, in first);
        if (hash is not null)
        {
            hash.AdoptDiskSnapshot(store, hash.WriteDiskSnapshot(store));
        }
        else
        {
            tree!.AdoptDiskSnapshot(store, tree.WriteDiskSnapshot(store));
        }

        // What a failed transaction does and then undoes; a read that fails here would leave the undo half done.
        index.Update(address, in first, in second);
        index.Update(address, in second, in first);
        index.Remove(address, in first);
        index.Insert(address, in first);

        Assert.Equal(0, store.BlockReads);
        _ = Assert.Throws<DuplicateKeyException>(() => index.ValidateInsert(in first));
        index.ValidateInsert(in second);
    }

    [Fact]
    public void TryAddInMemory_WhenKeyIsRemovedFromDisk_MapsItWithoutReadingBlocks()
    {
        DirectKeyMap<int> map = new();
        InMemoryBlockStore store = new();
        RowAddress address = new(0U, 1, 1);
        Assert.True(map.TryAddInMemory(7, address));
        map.AdoptDiskSnapshot(store, map.WriteDiskSnapshot(store, CreateIntCodec()));
        Assert.True(map.Remove(7));
        int reads = store.BlockReads;

        Assert.True(map.TryAddInMemory(7, address));
        Assert.True(map.TryAddInMemory(8, new RowAddress(0U, 2, 1)));
        Assert.False(map.TryAddInMemory(8, address));

        Assert.Equal(reads, store.BlockReads);
        Assert.True(map.TryGetValue(7, out RowAddress found));
        Assert.Equal(address, found);
    }

    [Fact]
    public void ComputeStableHash_WhenNullableFloatDoubleDecimalOrNan_MatchesCanonicalHash()
    {
        KeyCodec<double> dCodec = CreateDoubleCodec();
        double nan1 = BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0001L);
        double nan2 = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8_0000_0000_0005L));
        double negZero = -0.0;
        double posZero = 0.0;

        Assert.Equal(
            DiskIndexStore<double>.ComputeStableHash(dCodec, in nan1),
            DiskIndexStore<double>.ComputeStableHash(dCodec, in nan2));
        Assert.Equal(
            DiskIndexStore<double>.ComputeStableHash(dCodec, in negZero),
            DiskIndexStore<double>.ComputeStableHash(dCodec, in posZero));

        KeyCodec<double?> ndCodec = CreateNullableDoubleCodec();
        double? nNegZero = -0.0;
        double? nPosZero = 0.0;
        double? nNan1 = nan1;
        double? nNan2 = nan2;

        Assert.Equal(
            DiskIndexStore<double?>.ComputeStableHash(ndCodec, in nNegZero),
            DiskIndexStore<double?>.ComputeStableHash(ndCodec, in nPosZero));
        Assert.Equal(
            DiskIndexStore<double?>.ComputeStableHash(ndCodec, in nNan1),
            DiskIndexStore<double?>.ComputeStableHash(ndCodec, in nNan2));

        KeyCodec<float?> nfCodec = CreateNullableFloatCodec();
        float? nfNegZero = -0.0f;
        float? nfPosZero = 0.0f;
        float? nfNan1 = BitConverter.Int32BitsToSingle(0x7FC0_0001);
        float? nfNan2 = BitConverter.Int32BitsToSingle(unchecked((int)0xFFC0_0007));

        Assert.Equal(
            DiskIndexStore<float?>.ComputeStableHash(nfCodec, in nfNegZero),
            DiskIndexStore<float?>.ComputeStableHash(nfCodec, in nfPosZero));
        Assert.Equal(
            DiskIndexStore<float?>.ComputeStableHash(nfCodec, in nfNan1),
            DiskIndexStore<float?>.ComputeStableHash(nfCodec, in nfNan2));

        KeyCodec<decimal?> ndecCodec = CreateNullableDecimalCodec();
        decimal? d1 = 1.0m;
        decimal? d2 = 1.000m;
        decimal? z1 = 0m;
        decimal? z2 = -0.00m;

        Assert.Equal(
            DiskIndexStore<decimal?>.ComputeStableHash(ndecCodec, in d1),
            DiskIndexStore<decimal?>.ComputeStableHash(ndecCodec, in d2));
        Assert.Equal(
            DiskIndexStore<decimal?>.ComputeStableHash(ndecCodec, in z1),
            DiskIndexStore<decimal?>.ComputeStableHash(ndecCodec, in z2));
    }

    [Fact]
    public void ReadDirectory_WhenTruncatedOrOversizedOrMismatchedEntryCount_ThrowsCorruption()
    {
        KeyCodec<int> codec = CreateIntCodec();
        InMemoryBlockStore blockStore = new();

        // 1. Truncated null address table with leafCount == 0 (12 bytes total, claims 3 null addresses).
        byte[] truncatedNulls = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(truncatedNulls.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(truncatedNulls.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(truncatedNulls.AsSpan(8, 4), 3);
        _ = Assert.Throws<DatabaseCorruptionException>(() =>
            DiskIndexStore<int>.ReadDirectory(new ArrayDirectoryReader(truncatedNulls), blockStore, codec, null, isHashMode: false));

        // 2. Huge nullCount must fail bounds check with DatabaseCorruptionException instead of OutOfMemoryException.
        byte[] hugeNulls = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(hugeNulls.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(hugeNulls.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(hugeNulls.AsSpan(8, 4), 0x7FFF_0000);
        _ = Assert.Throws<DatabaseCorruptionException>(() =>
            DiskIndexStore<int>.ReadDirectory(new ArrayDirectoryReader(hugeNulls), blockStore, codec, null, isHashMode: false));

        // 3. Mismatched entryCount vs sum(leaf.Count).
        byte[] mismatch = new byte[12 + 24];
        BinaryPrimitives.WriteInt32LittleEndian(mismatch.AsSpan(0, 4), 99);  // claims 99 entries
        BinaryPrimitives.WriteInt32LittleEndian(mismatch.AsSpan(4, 4), 1);   // 1 leaf
        BinaryPrimitives.WriteInt32LittleEndian(mismatch.AsSpan(8, 4), 0);   // 0 nulls
        BinaryPrimitives.WriteInt64LittleEndian(mismatch.AsSpan(12, 8), 0L); // offset
        BinaryPrimitives.WriteInt32LittleEndian(mismatch.AsSpan(20, 4), 16); // length
        BinaryPrimitives.WriteUInt32LittleEndian(mismatch.AsSpan(24, 4), 0U); // hash
        BinaryPrimitives.WriteInt32LittleEndian(mismatch.AsSpan(28, 4), 1);  // leaf count = 1 != 99
        BinaryPrimitives.WriteInt32LittleEndian(mismatch.AsSpan(32, 4), 42); // maxKey = 42
        _ = Assert.Throws<DatabaseCorruptionException>(() =>
            DiskIndexStore<int>.ReadDirectory(new ArrayDirectoryReader(mismatch), blockStore, codec, null, isHashMode: false));
    }

    [Fact]
    public void TableIndex_WhenCustomStringComparerPassed_HonorsComparerOnSelfUpdateAndDisablesDiskIndex()
    {
        IndexSchema schema = new(new IndexId(103U), "ci_name_idx", [0], isUnique: true, isOrdered: false);
        KeyCodec<string?> strCodec = new(
            static (in string? s) => 4 + (s is null ? 0 : s.Length),
            static (ref DataWriter w, in string? s) => w.Write(s is null ? -1 : s.Length),
            static (ref DataReader r) => r.ReadInt32() < 0 ? null : string.Empty);

        TableIndex<NameRow, string?> index = new(
            schema,
            static (in NameRow r) => r.Name,
            customComparer: StringComparer.OrdinalIgnoreCase,
            keyCodec: strCodec);

        Assert.False(index.SupportsDiskSnapshot);

        RowAddress addr = new(0U, 1, 1);
        NameRow lower = new() { Name = "alice" };
        NameRow upper = new() { Name = "ALICE" };

        index.Insert(addr, in lower);
        // Self-update changing only casing must not falsely throw DuplicateKeyException.
        index.ValidateUpdate(in lower, in upper);
        index.Update(addr, in lower, in upper);

        Assert.True(index.TryFindUnique("aLiCe", out RowAddress found));
        Assert.Equal(addr, found);
    }

    [Fact]
    public void KeyPayload_WhenByteArrayOrReadOnlyMemory_AccountsHeapBytesInDiskCache()
    {
        byte[] payload = new byte[16_384];
        ReadOnlyMemory<byte> rom = new(payload);

        Assert.True(IndexMemoryEstimate.KeyPayload(in payload) >= 16_384L);
        Assert.True(IndexMemoryEstimate.KeyPayload(in rom) >= 16_384L);

        IndexSchema schema = new(new IndexId(104U), "bytes_idx", [0], isUnique: false, isOrdered: false);
        TableIndex<BytesRow, byte[]> index = new(schema, static (in BytesRow r) => r.Data!, keyCodec: CreateBytesCodec());
        InMemoryBlockStore store = new();

        for (int i = 0; i < 4; i++)
        {
            byte[] key = new byte[8_192];
            key[0] = (byte)i;
            BytesRow row = new() { Data = key };
            index.Insert(new RowAddress(0U, (ushort)(i + 1), 1), in row);
        }

        DiskIndexPendingHandle pending = index.WriteDiskSnapshot(store);
        index.AdoptDiskSnapshot(store, pending);

        // Lookup faults a leaf with 8 KB byte[] key(s); reported cache bytes must reflect the byte[] payload.
        byte[] probe = new byte[8_192];
        probe[0] = 2;
        IndexAddressCursor cur = index.Seek(probe);
        Assert.True(cur.TryGetNext(out _));
        Assert.True(store.ReportedCacheBytes >= 8_192L, $"Expected cache bytes >= 8192, got {store.ReportedCacheBytes}.");
    }

    [Fact]
    public void CopyTop_WhenNullsFillDestination_ReturnsWithoutLoadingDiskLeaves()
    {
        IndexSchema schema = new(new IndexId(105U), "nullable_name_idx", [0], isUnique: false, isOrdered: true);
        KeyCodec<string?> strCodec = new(
            static (in string? s) => 4 + (s is null ? 0 : s.Length),
            static (ref DataWriter w, in string? s) =>
            {
                if (s is null)
                {
                    w.Write(-1);
                }
                else
                {
                    w.Write(s.Length);
                    for (int i = 0; i < s.Length; i++)
                    {
                        w.Write((byte)s[i]);
                    }
                }
            },
            static (ref DataReader r) =>
            {
                int len = r.ReadInt32();
                if (len < 0)
                {
                    return null;
                }

                char[] chars = new char[len];
                for (int i = 0; i < len; i++)
                {
                    chars[i] = (char)r.ReadByte();
                }

                return new string(chars);
            });

        OrderedTableIndex<NameRow, string?> index = new(schema, static (in NameRow r) => r.Name, keyCodec: strCodec);
        InMemoryBlockStore store = new();

        for (int i = 0; i < 5; i++)
        {
            NameRow nullRow = new() { Name = null };
            index.Insert(new RowAddress(0U, (ushort)(i + 1), 1), in nullRow);
        }

        for (int i = 0; i < 10; i++)
        {
            NameRow row = new() { Name = $"k_{i:D2}" };
            index.Insert(new RowAddress(0U, (ushort)(i + 20), 1), in row);
        }

        DiskIndexPendingHandle pending = index.WriteDiskSnapshot(store);
        index.AdoptDiskSnapshot(store, pending);

        Span<RowAddress> top3 = stackalloc RowAddress[3];
        int copied = index.CopyTop(top3, descending: false);
        Assert.Equal(3, copied);
        Assert.Equal(0, store.BlockReads);

        // Descending Top-3 must load leaves and return k_09, k_08, k_07 before nulls.
        Span<RowAddress> desc3 = stackalloc RowAddress[3];
        int descCopied = index.CopyTop(desc3, descending: true);
        Assert.Equal(3, descCopied);
        Assert.Equal(new RowAddress(0U, 29, 1), desc3[0]);
        Assert.Equal(new RowAddress(0U, 28, 1), desc3[1]);
        Assert.Equal(new RowAddress(0U, 27, 1), desc3[2]);
    }
}
