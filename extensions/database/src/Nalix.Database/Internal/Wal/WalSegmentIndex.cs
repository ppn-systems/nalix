// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed class WalSegmentIndex(LogSequenceNumber baseLsn)
{
    private const int HeaderSize = 20;
    private const int EntrySize = 20;
    private const byte IndexVersion = 1;

    private static ReadOnlySpan<byte> IndexMagic => "NLXIDX"u8;

    private readonly LogSequenceNumber _baseLsn = baseLsn;
    private WalIndexEntry[] _entries = [];
    private int _count;
    private int _flushedCount;
    private bool _isDiskSynced;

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
        _isDiskSynced = false;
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

    public int CountEntriesBefore(long byteOffset)
    {
        int count = _count;
        while (count > 0 && _entries[count - 1].ByteOffset >= byteOffset)
        {
            count--;
        }

        return count;
    }

    /// <summary>
    /// Writes the entries that the <c>.idx</c> file lacks. The file only speeds up opening and streaming and is rebuilt
    /// from the log when it is not usable, so a failure never fails the commit that is already in the log.
    /// </summary>
    public void FlushToDevice(IStorageDevice device, string segmentFileName, bool flushToDisk)
    {
        try
        {
            this.WritePendingEntries(device, segmentFileName, flushToDisk);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            this.ForgetFile();
        }
    }

    /// <summary>
    /// Makes the next write start with an empty file: after a failure nothing in the present one can be relied on, and an
    /// encrypted page that was overwritten half way cannot even be read to add entries to it.
    /// </summary>
    private void ForgetFile()
    {
        _flushedCount = 0;
        _isDiskSynced = false;
    }

    private static bool IsFileFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or DatabaseEncryptionException;

    private void WritePendingEntries(IStorageDevice device, string segmentFileName, bool flushToDisk)
    {
        if (_flushedCount >= _count && _count > 0)
        {
            if (!flushToDisk || _isDiskSynced)
            {
                return;
            }

            string syncedIdxName = GetIndexFileName(segmentFileName);
            using IStorageFile syncedFile = device.OpenFile(syncedIdxName, writable: true);
            syncedFile.Flush(flushToDisk: true);
            _isDiskSynced = true;
            return;
        }

        string idxFileName = GetIndexFileName(segmentFileName);
        bool truncate = _flushedCount == 0;
        using IStorageFile file = device.OpenFile(idxFileName, writable: true, truncate: truncate);
        if (truncate || file.Length < HeaderSize)
        {
            Span<byte> hdr = stackalloc byte[HeaderSize];
            IndexMagic.CopyTo(hdr[..6]);
            hdr[6] = IndexVersion;
            hdr[7] = 0;
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), _baseLsn.Value);
            uint hdrHash = XxHash32.Compute(hdr[..16]);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), hdrHash);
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
                Span<byte> hashInput = stackalloc byte[20];
                for (int i = 0; i < pending; i++)
                {
                    int entryIndex = _flushedCount + i;
                    WalIndexEntry entry = _entries[entryIndex];
                    Span<byte> dst = buf.AsSpan(i * EntrySize, EntrySize);
                    BinaryPrimitives.WriteUInt64LittleEndian(dst[..8], entry.Lsn);
                    BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(8, 8), entry.ByteOffset);

                    BinaryPrimitives.WriteInt32LittleEndian(hashInput[..4], entryIndex);
                    dst[..16].CopyTo(hashInput.Slice(4, 16));
                    uint entryHash = XxHash32.Compute(hashInput);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(16, 4), entryHash);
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

        if (truncate)
        {
            file.SetLength(HeaderSize + ((long)_count * EntrySize));
        }

        file.Flush(flushToDisk);
        _isDiskSynced = flushToDisk;
    }

    public void TruncateToCount(int count, IStorageDevice device, string segmentFileName)
    {
        if (count < 0)
        {
            count = 0;
        }

        _count = count;
        _isDiskSynced = false;
        if (_flushedCount > count)
        {
            _flushedCount = count;
            string idxFileName = GetIndexFileName(segmentFileName);
            try
            {
                if (device.FileExists(idxFileName))
                {
                    using IStorageFile file = device.OpenFile(idxFileName, writable: true);
                    file.SetLength(HeaderSize + ((long)count * EntrySize));
                }
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                this.ForgetFile();
            }
        }
    }

    public static bool TryLoad(
        IStorageDevice device,
        string segmentFileName,
        LogSequenceNumber expectedBaseLsn,
        long preambleEnd,
        long segmentFileLength,
        out WalSegmentIndex? loaded)
    {
        loaded = null;
        string idxFileName = GetIndexFileName(segmentFileName);
        if (!device.FileExists(idxFileName))
        {
            return false;
        }

        try
        {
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

            uint expectedHdrHash = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            if (XxHash32.Compute(hdr[..16]) != expectedHdrHash)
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
                    long prevOffset = 0L;
                    Span<byte> hashInput = stackalloc byte[20];
                    for (int i = 0; i < entryCount; i++)
                    {
                        ReadOnlySpan<byte> src = buf.AsSpan(i * EntrySize, EntrySize);
                        ulong lsn = BinaryPrimitives.ReadUInt64LittleEndian(src[..8]);
                        long byteOffset = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(8, 8));
                        uint expectedEntryHash = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(16, 4));

                        BinaryPrimitives.WriteInt32LittleEndian(hashInput[..4], i);
                        src[..16].CopyTo(hashInput.Slice(4, 16));
                        if (XxHash32.Compute(hashInput) != expectedEntryHash)
                        {
                            return false;
                        }

                        bool validOffset = i == 0 ? byteOffset == preambleEnd : byteOffset > prevOffset;
                        if (lsn <= prevLsn || !validOffset || byteOffset >= segmentFileLength)
                        {
                            return false;
                        }

                        index._entries[i] = new WalIndexEntry(lsn, byteOffset);
                        prevLsn = lsn;
                        prevOffset = byteOffset;
                    }

                    index._count = entryCount;
                    index._flushedCount = entryCount;
                    index._isDiskSynced = true;
                }
                finally
                {
                    BufferLease.ByteArrayPool.Return(buf);
                }
            }

            loaded = index;
            return true;
        }
        catch (DatabaseEncryptionException ex)
            when (ex.ErrorCode is DatabaseEncryptionErrorCode.AuthenticationFailed or
                DatabaseEncryptionErrorCode.CorruptedFileHeader or
                DatabaseEncryptionErrorCode.UnsupportedFormatVersion)
        {
            // Also when a cut left a version field that no version ever had: the index is rebuilt from the log.
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
