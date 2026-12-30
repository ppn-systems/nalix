// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed class WalSegmentIndex(LogSequenceNumber baseLsn)
{
    private const int HeaderSize = 16;
    private const int EntrySize = 16;
    private const byte IndexVersion = 1;

    private static ReadOnlySpan<byte> IndexMagic => "NLXIDX"u8;

    private readonly LogSequenceNumber _baseLsn = baseLsn;
    private WalIndexEntry[] _entries = [];
    private int _count;
    private int _flushedCount;

    public int Count => _count;

    public WalIndexEntry this[int index] => _entries[index];

    public LogSequenceNumber MaxLsn
        => _count > 0 ? new LogSequenceNumber(_entries[_count - 1].Lsn) : _baseLsn;

    public static string GetIndexFileName(string segmentFileName)
        => string.Concat(segmentFileName.AsSpan(0, segmentFileName.Length - 4), ".idx");

    public void Append(ulong lsn, long byteOffset)
    {
        if (_count == _entries.Length)
        {
            int newCap = _entries.Length == 0 ? 16 : _entries.Length * 2;
            Array.Resize(ref _entries, newCap);
        }

        _entries[_count++] = new WalIndexEntry(lsn, byteOffset);
    }

    public int FindFirstEntryAfter(LogSequenceNumber afterLsn)
    {
        int lo = 0;
        int hi = _count - 1;
        int ans = -1;
        ulong target = afterLsn.Value;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_entries[mid].Lsn > target)
            {
                ans = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return ans;
    }

    public void FlushToDevice(IStorageDevice device, string segmentFileName, bool flushToDisk)
    {
        if (_flushedCount >= _count && _count > 0)
        {
            return;
        }

        string idxFileName = GetIndexFileName(segmentFileName);
        using IStorageFile file = device.OpenFile(idxFileName, writable: true);
        if (file.Length < HeaderSize)
        {
            Span<byte> hdr = stackalloc byte[HeaderSize];
            IndexMagic.CopyTo(hdr[..6]);
            hdr[6] = IndexVersion;
            hdr[7] = 0;
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), _baseLsn.Value);
            file.WriteAt(0L, hdr);
            _flushedCount = 0;
        }

        int pending = _count - _flushedCount;
        if (pending > 0)
        {
            int byteCount = pending * EntrySize;
            byte[] buf = BufferLease.ByteArrayPool.Rent(byteCount);
            try
            {
                for (int i = 0; i < pending; i++)
                {
                    WalIndexEntry entry = _entries[_flushedCount + i];
                    Span<byte> dst = buf.AsSpan(i * EntrySize, EntrySize);
                    BinaryPrimitives.WriteUInt64LittleEndian(dst[..8], entry.Lsn);
                    BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(8, 8), entry.ByteOffset);
                }

                long writeOffset = HeaderSize + ((long)_flushedCount * EntrySize);
                file.WriteAt(writeOffset, buf.AsSpan(0, byteCount));
                _flushedCount = _count;
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(buf);
            }
        }

        file.Flush(flushToDisk);
    }

    public void TruncateToCount(int count, IStorageDevice device, string segmentFileName)
    {
        if (count < 0)
        {
            count = 0;
        }

        _count = count;
        if (_flushedCount > count)
        {
            _flushedCount = count;
            string idxFileName = GetIndexFileName(segmentFileName);
            if (device.FileExists(idxFileName))
            {
                using IStorageFile file = device.OpenFile(idxFileName, writable: true);
                file.SetLength(HeaderSize + ((long)count * EntrySize));
            }
        }
    }

    public static bool TryLoad(
        IStorageDevice device,
        string segmentFileName,
        LogSequenceNumber expectedBaseLsn,
        long segmentFileLength,
        out WalSegmentIndex? loaded)
    {
        loaded = null;
        string idxFileName = GetIndexFileName(segmentFileName);
        if (!device.FileExists(idxFileName))
        {
            return false;
        }

        using IStorageFile file = device.OpenFile(idxFileName, writable: false);
        long fileLen = file.Length;
        if (fileLen < HeaderSize || ((fileLen - HeaderSize) % EntrySize) != 0L)
        {
            return false;
        }

        Span<byte> hdr = stackalloc byte[HeaderSize];
        if (file.ReadAt(0L, hdr) != HeaderSize ||
            !hdr[..6].SequenceEqual(IndexMagic) ||
            hdr[6] != IndexVersion)
        {
            return false;
        }

        ulong baseLsnVal = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(8, 8));
        if (baseLsnVal != expectedBaseLsn.Value)
        {
            return false;
        }

        int entryCount = (int)((fileLen - HeaderSize) / EntrySize);
        WalSegmentIndex index = new(expectedBaseLsn);
        if (entryCount > 0)
        {
            int payloadBytes = entryCount * EntrySize;
            byte[] buf = BufferLease.ByteArrayPool.Rent(payloadBytes);
            try
            {
                if (file.ReadAt(HeaderSize, buf.AsSpan(0, payloadBytes)) != payloadBytes)
                {
                    return false;
                }

                index._entries = new WalIndexEntry[entryCount];
                ulong prevLsn = 0UL;
                for (int i = 0; i < entryCount; i++)
                {
                    ReadOnlySpan<byte> src = buf.AsSpan(i * EntrySize, EntrySize);
                    ulong lsn = BinaryPrimitives.ReadUInt64LittleEndian(src[..8]);
                    long byteOffset = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(8, 8));
                    if (lsn <= prevLsn || byteOffset < 16L || byteOffset >= segmentFileLength)
                    {
                        return false;
                    }

                    index._entries[i] = new WalIndexEntry(lsn, byteOffset);
                    prevLsn = lsn;
                }

                index._count = entryCount;
                index._flushedCount = entryCount;
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(buf);
            }
        }

        loaded = index;
        return true;
    }
}
