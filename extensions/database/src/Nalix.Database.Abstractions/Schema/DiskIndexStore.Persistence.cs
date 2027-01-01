// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Nalix.Codec.Extensions;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Schema;

internal sealed partial class DiskIndexStore<TKey>
{
    /// <summary>
    /// Writes a merged snapshot of <paramref name="existing"/> (if any) combined with sorted overlay entries,
    /// returning a pending handle to adopt once the snapshot file commits.
    /// </summary>
    public static DiskIndexPendingHandle WriteMergedOrdered(
        IDiskIndexWriter writer,
        KeyCodec<TKey> codec,
        Comparison<TKey>? comparison,
        DiskIndexStore<TKey>? existing,
        List<OrderedEntry> overlaySorted,
        Func<TKey, RowAddress, bool>? skipDiskEntry,
        RowAddress[] nullAddresses,
        bool overlayEmpty)
    {
        if (existing is not null && overlayEmpty && nullAddresses.Length == existing._nullAddresses.Length)
        {
            return CopyUnchanged(writer, codec, comparison, existing, nullAddresses);
        }

        List<LeafMeta> metas = [];
        List<TKey> maxKeys = [];
        List<OrderedEntry> batch = new(MaxEntriesPerLeaf);
        int batchRawBytes = 0;
        int totalEntries = 0;

        int overlayPos = 0;
        int diskLeaf = 0;
        LeafData? currentDiskLeaf = null;
        int diskPos = 0;

        bool AdvanceDisk(out TKey diskKey, out RowAddress diskAddr)
        {
            while (true)
            {
                if (existing is null)
                {
                    diskKey = default!;
                    diskAddr = RowAddress.Null;
                    return false;
                }

                while (currentDiskLeaf is null || diskPos >= currentDiskLeaf.Count)
                {
                    if (diskLeaf >= existing._metas.Length)
                    {
                        diskKey = default!;
                        diskAddr = RowAddress.Null;
                        return false;
                    }

                    currentDiskLeaf = existing.LoadLeafUncached(diskLeaf++);
                    diskPos = 0;
                }

                diskKey = currentDiskLeaf.Keys[diskPos];
                diskAddr = currentDiskLeaf.Addresses[diskPos];
                diskPos++;
                if (skipDiskEntry is null || !skipDiskEntry(diskKey, diskAddr))
                {
                    return true;
                }
            }
        }

        bool hasDisk = AdvanceDisk(out TKey dk, out RowAddress da);
        while (hasDisk || overlayPos < overlaySorted.Count)
        {
            OrderedEntry next;
            if (!hasDisk)
            {
                next = overlaySorted[overlayPos++];
            }
            else if (overlayPos >= overlaySorted.Count)
            {
                next = new OrderedEntry(dk, da);
                hasDisk = AdvanceDisk(out dk, out da);
            }
            else
            {
                OrderedEntry ov = overlaySorted[overlayPos];
                int cmp = CompareKeysStatic(dk, ov.Key, comparison);
                if (cmp < 0 || (cmp == 0 && CompareAddresses(da, ov.Address) <= 0))
                {
                    next = new OrderedEntry(dk, da);
                    hasDisk = AdvanceDisk(out dk, out da);
                }
                else
                {
                    next = ov;
                    overlayPos++;
                }
            }

            TKey nextKey = next.Key;
            int entryBytes = codec.GetSize(in nextKey) + 8;
            if (batch.Count > 0 && (batch.Count >= MaxEntriesPerLeaf || batchRawBytes + entryBytes > TargetLeafRawBytes))
            {
                FlushOrderedLeaf(writer, codec, batch, batchRawBytes, metas, maxKeys);
                batch.Clear();
                batchRawBytes = 0;
            }

            batch.Add(next);
            batchRawBytes += entryBytes;
            totalEntries++;
        }

        if (batch.Count > 0)
        {
            FlushOrderedLeaf(writer, codec, batch, batchRawBytes, metas, maxKeys);
        }

        LeafMeta[] metaArr = [.. metas];
        TKey[] maxKeyArr = [.. maxKeys];
        WriteDirectory(writer, codec, isHashMode: false, metaArr, maxKeyArr, maxHashes: null, nullAddresses, totalEntries);
        return new DiskIndexPendingHandle(
            new PendingState(codec, comparison, isHashMode: false, metaArr, maxKeyArr, maxHashes: null, nullAddresses, totalEntries));
    }

    /// <summary>
    /// Writes a merged hash-sorted snapshot of <paramref name="existing"/> combined with sorted overlay entries.
    /// </summary>
    public static DiskIndexPendingHandle WriteMergedHash(
        IDiskIndexWriter writer,
        KeyCodec<TKey> codec,
        DiskIndexStore<TKey>? existing,
        List<HashEntry> overlaySorted,
        Func<TKey, RowAddress, bool>? skipDiskEntry,
        RowAddress[] nullAddresses,
        bool overlayEmpty)
    {
        if (existing is not null && overlayEmpty && nullAddresses.Length == existing._nullAddresses.Length)
        {
            return CopyUnchanged(writer, codec, comparison: null, existing, nullAddresses);
        }

        List<LeafMeta> metas = [];
        List<uint> maxHashes = [];
        List<HashEntry> batch = new(MaxEntriesPerLeaf);
        int batchRawBytes = 0;
        int totalEntries = 0;

        int overlayPos = 0;
        int diskLeaf = 0;
        LeafData? currentDiskLeaf = null;
        int diskPos = 0;

        bool AdvanceDisk(out uint diskHash, out TKey diskKey, out RowAddress diskAddr)
        {
            while (true)
            {
                if (existing is null)
                {
                    diskHash = 0U;
                    diskKey = default!;
                    diskAddr = RowAddress.Null;
                    return false;
                }

                while (currentDiskLeaf is null || diskPos >= currentDiskLeaf.Count)
                {
                    if (diskLeaf >= existing._metas.Length)
                    {
                        diskHash = 0U;
                        diskKey = default!;
                        diskAddr = RowAddress.Null;
                        return false;
                    }

                    currentDiskLeaf = existing.LoadLeafUncached(diskLeaf++);
                    diskPos = 0;
                }

                diskHash = currentDiskLeaf.Hashes![diskPos];
                diskKey = currentDiskLeaf.Keys[diskPos];
                diskAddr = currentDiskLeaf.Addresses[diskPos];
                diskPos++;
                if (skipDiskEntry is null || !skipDiskEntry(diskKey, diskAddr))
                {
                    return true;
                }
            }
        }

        bool hasDisk = AdvanceDisk(out uint dh, out TKey dk, out RowAddress da);
        while (hasDisk || overlayPos < overlaySorted.Count)
        {
            HashEntry next;
            if (!hasDisk)
            {
                next = overlaySorted[overlayPos++];
            }
            else if (overlayPos >= overlaySorted.Count)
            {
                next = new HashEntry(dh, dk, da);
                hasDisk = AdvanceDisk(out dh, out dk, out da);
            }
            else
            {
                HashEntry ov = overlaySorted[overlayPos];
                int cmp = dh.CompareTo(ov.Hash);
                if (cmp < 0 || (cmp == 0 && CompareAddresses(da, ov.Address) <= 0))
                {
                    next = new HashEntry(dh, dk, da);
                    hasDisk = AdvanceDisk(out dh, out dk, out da);
                }
                else
                {
                    next = ov;
                    overlayPos++;
                }
            }

            TKey nextKey = next.Key;
            int entryBytes = 4 + codec.GetSize(in nextKey) + 8;
            if (batch.Count > 0 && (batch.Count >= MaxEntriesPerLeaf || batchRawBytes + entryBytes > TargetLeafRawBytes))
            {
                FlushHashLeaf(writer, codec, batch, batchRawBytes, metas, maxHashes);
                batch.Clear();
                batchRawBytes = 0;
            }

            batch.Add(next);
            batchRawBytes += entryBytes;
            totalEntries++;
        }

        if (batch.Count > 0)
        {
            FlushHashLeaf(writer, codec, batch, batchRawBytes, metas, maxHashes);
        }

        LeafMeta[] metaArr = [.. metas];
        uint[] maxHashArr = [.. maxHashes];
        WriteDirectory(writer, codec, isHashMode: true, metaArr, maxKeys: null, maxHashArr, nullAddresses, totalEntries);
        return new DiskIndexPendingHandle(
            new PendingState(codec, comparison: null, isHashMode: true, metaArr, maxKeys: null, maxHashArr, nullAddresses, totalEntries));
    }

    /// <summary>
    /// Materializes a <see cref="DiskIndexStore{TKey}"/> from a previously written <see cref="DiskIndexPendingHandle"/>
    /// once its snapshot file is committed.
    /// </summary>
    public static DiskIndexStore<TKey> FromPending(IDiskBlockReader blockReader, DiskIndexPendingHandle handle)
    {
        PendingState state = (PendingState)handle.State;
        return new DiskIndexStore<TKey>(
            blockReader,
            state.Codec,
            state.Comparison,
            state.IsHashMode,
            state.Metas,
            state.MaxKeys,
            state.MaxHashes,
            state.NullAddresses,
            state.EntryCount);
    }

    /// <summary>
    /// Loads a <see cref="DiskIndexStore{TKey}"/> directory from the snapshot stream.
    /// </summary>
    public static DiskIndexStore<TKey> ReadDirectory(
        IDiskIndexReader reader,
        IDiskBlockReader blockReader,
        KeyCodec<TKey> codec,
        Comparison<TKey>? comparison,
        bool isHashMode)
    {
        Span<byte> lenSpan = stackalloc byte[4];
        reader.ReadDirectoryBytes(lenSpan);
        int dirBytes = BinaryPrimitives.ReadInt32LittleEndian(lenSpan);
        if (dirBytes < 12)
        {
            throw new DatabaseCorruptionException("Disk index directory has an invalid length.");
        }

        byte[] buf = BufferLease.ByteArrayPool.Rent(dirBytes);
        try
        {
            reader.ReadDirectoryBytes(buf.AsSpan(0, dirBytes));
            DataReader dr = new(buf.AsSpan(0, dirBytes));
            try
            {
                int entryCount = dr.ReadInt32();
                int leafCount = dr.ReadInt32();
                int nullCount = dr.ReadInt32();
                if (dr.IsFailed || entryCount < 0 || leafCount < 0 || nullCount < 0)
                {
                    throw new DatabaseCorruptionException("Disk index directory contains negative counts.");
                }

                const long AddressSizeBytes = 8L;
                long minLeafEntryBytes = isHashMode ? 24L : 20L;
                long requiredMinBytes = (nullCount * AddressSizeBytes) + (leafCount * minLeafEntryBytes);
                if (requiredMinBytes > dr.BytesRemaining)
                {
                    throw new DatabaseCorruptionException("Disk index directory counts exceed available payload bytes.");
                }

                RowAddress[] nullAddresses = nullCount == 0 ? [] : new RowAddress[nullCount];
                for (int i = 0; i < nullCount; i++)
                {
                    nullAddresses[i] = ReadAddress(ref dr);
                }

                if (dr.IsFailed)
                {
                    throw new DatabaseCorruptionException("Disk index directory null address table is truncated.");
                }

                LeafMeta[] metas = leafCount == 0 ? [] : new LeafMeta[leafCount];
                TKey[]? maxKeys = !isHashMode && leafCount > 0 ? new TKey[leafCount] : null;
                uint[]? maxHashes = isHashMode && leafCount > 0 ? new uint[leafCount] : null;
                long leafEntryTotal = 0L;

                for (int i = 0; i < leafCount; i++)
                {
                    long offset = dr.ReadInt64();
                    int length = dr.ReadInt32();
                    uint hash = dr.ReadUInt32();
                    int count = dr.ReadInt32();
                    if (dr.IsFailed || offset < 0L || length <= 0 || count <= 0)
                    {
                        throw new DatabaseCorruptionException($"Disk index directory entry {i} is invalid.");
                    }

                    leafEntryTotal += count;
                    metas[i] = new LeafMeta(offset, length, hash, count);
                    if (isHashMode)
                    {
                        maxHashes![i] = dr.ReadUInt32();
                    }
                    else
                    {
                        maxKeys![i] = codec.Read(ref dr);
                    }

                    if (dr.IsFailed)
                    {
                        throw new DatabaseCorruptionException($"Disk index directory fence key {i} is truncated.");
                    }
                }

                if (dr.BytesRemaining != 0)
                {
                    throw new DatabaseCorruptionException("Disk index directory contains unexpected trailing bytes.");
                }

                if (leafEntryTotal != entryCount)
                {
                    throw new DatabaseCorruptionException(
                        $"Disk index directory entry count ({entryCount}) does not match leaf total ({leafEntryTotal}).");
                }

                return new DiskIndexStore<TKey>(
                    blockReader,
                    codec,
                    comparison,
                    isHashMode,
                    metas,
                    maxKeys,
                    maxHashes,
                    nullAddresses,
                    entryCount);
            }
            finally
            {
                dr.Dispose();
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(buf);
        }
    }


    private static DiskIndexPendingHandle CopyUnchanged(
        IDiskIndexWriter writer,
        KeyCodec<TKey> codec,
        Comparison<TKey>? comparison,
        DiskIndexStore<TKey> existing,
        RowAddress[] nullAddresses)
    {
        LeafMeta[] metas = existing._metas.Length == 0 ? [] : new LeafMeta[existing._metas.Length];
        for (int i = 0; i < existing._metas.Length; i++)
        {
            LeafMeta old = existing._metas[i];
            byte[] rawBlock = existing._blockReader.RentBlock(old.Offset, old.Length, old.Hash);
            try
            {
                long newOffset = writer.AppendBlock(rawBlock.AsSpan(0, old.Length), out uint newHash);
                metas[i] = new LeafMeta(newOffset, old.Length, newHash, old.Count);
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(rawBlock);
            }
        }

        WriteDirectory(writer, codec, existing._isHashMode, metas, existing._maxKeys, existing._maxHashes, nullAddresses, existing._entryCount);
        return new DiskIndexPendingHandle(
            new PendingState(codec, comparison, existing._isHashMode, metas, existing._maxKeys, existing._maxHashes, nullAddresses, existing._entryCount));
    }

    private static void FlushOrderedLeaf(
        IDiskIndexWriter writer,
        KeyCodec<TKey> codec,
        List<OrderedEntry> batch,
        int rawLength,
        List<LeafMeta> metas,
        List<TKey> maxKeys)
    {
        byte[] rawBuf = BufferLease.ByteArrayPool.Rent(rawLength);
        try
        {
            DataWriter dw = new(rawBuf.AsSpan(0, rawLength));
            try
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    OrderedEntry e = batch[i];
                    TKey k = e.Key;
                    codec.Write(ref dw, in k);
                    WriteAddress(ref dw, e.Address);
                }
            }
            finally
            {
                dw.Dispose();
            }

            LeafMeta meta = WriteLeafBlock(writer, rawBuf.AsSpan(0, rawLength), batch.Count);
            metas.Add(meta);
            maxKeys.Add(batch[^1].Key);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rawBuf);
        }
    }

    private static void FlushHashLeaf(
        IDiskIndexWriter writer,
        KeyCodec<TKey> codec,
        List<HashEntry> batch,
        int rawLength,
        List<LeafMeta> metas,
        List<uint> maxHashes)
    {
        byte[] rawBuf = BufferLease.ByteArrayPool.Rent(rawLength);
        try
        {
            DataWriter dw = new(rawBuf.AsSpan(0, rawLength));
            try
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    HashEntry e = batch[i];
                    TKey k = e.Key;
                    dw.Write(e.Hash);
                    codec.Write(ref dw, in k);
                    WriteAddress(ref dw, e.Address);
                }
            }
            finally
            {
                dw.Dispose();
            }

            LeafMeta meta = WriteLeafBlock(writer, rawBuf.AsSpan(0, rawLength), batch.Count);
            metas.Add(meta);
            maxHashes.Add(batch[^1].Hash);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rawBuf);
        }
    }

    private static LeafMeta WriteLeafBlock(IDiskIndexWriter writer, ReadOnlySpan<byte> raw, int entryCount)
    {
        bool canCompress = writer.Compress && raw.Length >= 128 && raw.Length <= MaxLz4InputBytes;
        int maxPayload = canCompress ? Math.Max(raw.Length, LZ4BlockEncoder.GetMaxLength(raw.Length)) : raw.Length;
        byte[] blockBuf = BufferLease.ByteArrayPool.Rent(LeafHeaderSize + maxPayload);
        try
        {
            Span<byte> payloadDest = blockBuf.AsSpan(LeafHeaderSize, maxPayload);
            int storedLength = raw.Length;
            if (canCompress)
            {
                int encoded = LZ4Codec.Encode(raw, payloadDest);
                if (encoded > 0 && encoded < raw.Length)
                {
                    storedLength = encoded;
                }
                else
                {
                    raw.CopyTo(payloadDest);
                }
            }
            else
            {
                raw.CopyTo(payloadDest);
            }

            Span<byte> header = blockBuf.AsSpan(0, LeafHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(header[..4], LeafMagic);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), entryCount);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), raw.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(12, 4), storedLength);

            int totalLen = LeafHeaderSize + storedLength;
            long offset = writer.AppendBlock(blockBuf.AsSpan(0, totalLen), out uint hash);
            return new LeafMeta(offset, totalLen, hash, entryCount);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(blockBuf);
        }
    }

    private static void WriteDirectory(
        IDiskIndexWriter writer,
        KeyCodec<TKey> codec,
        bool isHashMode,
        LeafMeta[] metas,
        TKey[]? maxKeys,
        uint[]? maxHashes,
        RowAddress[] nullAddresses,
        int entryCount)
    {
        int dirBytes = 12 + (nullAddresses.Length * 8);
        for (int i = 0; i < metas.Length; i++)
        {
            dirBytes += 20 + (isHashMode ? 4 : codec.GetSize(in maxKeys![i]));
        }

        byte[] buf = BufferLease.ByteArrayPool.Rent(4 + dirBytes);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), dirBytes);
            DataWriter dw = new(buf.AsSpan(4, dirBytes));
            try
            {
                dw.Write(entryCount);
                dw.Write(metas.Length);
                dw.Write(nullAddresses.Length);
                for (int i = 0; i < nullAddresses.Length; i++)
                {
                    WriteAddress(ref dw, nullAddresses[i]);
                }

                for (int i = 0; i < metas.Length; i++)
                {
                    LeafMeta meta = metas[i];
                    dw.Write(meta.Offset);
                    dw.Write(meta.Length);
                    dw.Write(meta.Hash);
                    dw.Write(meta.Count);
                    if (isHashMode)
                    {
                        dw.Write(maxHashes![i]);
                    }
                    else
                    {
                        codec.Write(ref dw, in maxKeys![i]);
                    }
                }
            }
            finally
            {
                dw.Dispose();
            }

            writer.WriteDirectoryBytes(buf.AsSpan(0, 4 + dirBytes));
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(buf);
        }
    }


    private LeafData LoadLeafUncached(int leafIndex)
    {
        LeafMeta meta = _metas[leafIndex];
        byte[] blockBuf = _blockReader.RentBlock(meta.Offset, meta.Length, meta.Hash);
        byte[]? rawBuf = null;
        try
        {
            ReadOnlySpan<byte> block = blockBuf.AsSpan(0, meta.Length);
            if (block.Length < LeafHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(block[..4]) != LeafMagic)
            {
                throw new DatabaseCorruptionException($"Disk index leaf {leafIndex} has an invalid header.");
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(block.Slice(4, 4));
            int rawLength = BinaryPrimitives.ReadInt32LittleEndian(block.Slice(8, 4));
            int storedLength = BinaryPrimitives.ReadInt32LittleEndian(block.Slice(12, 4));
            if (count != meta.Count ||
                rawLength <= 0 ||
                storedLength <= 0 ||
                storedLength != block.Length - LeafHeaderSize ||
                rawLength < storedLength ||
                rawLength > storedLength * 256L)
            {
                throw new DatabaseCorruptionException($"Disk index leaf {leafIndex} contains invalid metadata.");
            }

            ReadOnlySpan<byte> stored = block.Slice(LeafHeaderSize, storedLength);
            ReadOnlySpan<byte> raw = stored;
            if (storedLength != rawLength)
            {
                rawBuf = BufferLease.ByteArrayPool.Rent(rawLength);
                if (!LZ4Codec.TryDecode(stored, rawBuf.AsSpan(0, rawLength), out int decoded) || decoded != rawLength)
                {
                    throw new DatabaseCorruptionException($"Disk index leaf {leafIndex} failed LZ4 decompression.");
                }

                raw = rawBuf.AsSpan(0, rawLength);
            }

            long minEntryBytes = _isHashMode ? 12L : 8L;
            if (count * minEntryBytes > raw.Length)
            {
                throw new DatabaseCorruptionException($"Disk index leaf {leafIndex} entry count ({count}) exceeds payload size ({raw.Length}).");
            }

            TKey[] keys = new TKey[count];
            RowAddress[] addresses = new RowAddress[count];
            uint[]? hashes = _isHashMode ? new uint[count] : null;
            long payloadExtraBytes = 0L;

            DataReader dr = new(raw);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (_isHashMode)
                    {
                        hashes![i] = dr.ReadUInt32();
                    }

                    TKey key = _codec.Read(ref dr);
                    RowAddress addr = ReadAddress(ref dr);
                    if (dr.IsFailed)
                    {
                        throw new DatabaseCorruptionException($"Disk index leaf {leafIndex} entry {i} is truncated.");
                    }

                    keys[i] = key;
                    addresses[i] = addr;
                    payloadExtraBytes += EstimateKeyPayloadBytes(_codec, in key);
                }

                if (dr.BytesRemaining != 0)
                {
                    throw new DatabaseCorruptionException($"Disk index leaf {leafIndex} contains unexpected trailing bytes.");
                }
            }
            finally
            {
                dr.Dispose();
            }

            long estimatedBytes = 64L
                + 24L + ((long)count * Unsafe.SizeOf<TKey>())
                + 24L + ((long)count * Unsafe.SizeOf<RowAddress>())
                + (_isHashMode ? 24L + ((long)count * sizeof(uint)) : 0L)
                + payloadExtraBytes;
            return new LeafData(keys, addresses, hashes, count, estimatedBytes);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(blockBuf);
            if (rawBuf is not null)
            {
                BufferLease.ByteArrayPool.Return(rawBuf);
            }
        }
    }

}
