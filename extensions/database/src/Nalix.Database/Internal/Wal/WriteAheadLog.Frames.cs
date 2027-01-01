// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    private const int FrameHashOffset = 36;

    /// <summary>The header of one commit frame.</summary>
    private readonly struct CommitFrame(ReadOnlySpan<byte> header)
    {
        public ulong Lsn { get; } = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(4, 8));

        public long TimestampUnixMs { get; } = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(12, 8));

        /// <summary>Gets the highest LSN that was known to be on the disk when this frame was written.</summary>
        public ulong SyncedLsn { get; } = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(20, 8));

        public uint OperationCount { get; } = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(28, 4));

        public int PayloadLength { get; } = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(32, 4));

        public uint Hash { get; } = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(FrameHashOffset, 4));

        /// <summary>
        /// Gets the LSN of the frame written before this one. LSNs alone cannot prove that no commit is missing between
        /// two frames, because a commit that touched only ephemeral tables uses up an LSN without writing a frame.
        /// </summary>
        public ulong PrevLsn { get; } = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(40, 8));

        public int TotalLength => CommitHeaderSize + this.PayloadLength;
    }

    /// <summary>What a scan behind a damaged region of a segment found.</summary>
    private readonly struct FrameScan(long resumeOffset, bool found, ulong maxSyncedLsn, ulong lastLsn, long end)
    {
        /// <summary>Gets the offset of the first intact frame that does not depend on a missing commit, or <c>-1</c>.</summary>
        public long ResumeOffset { get; } = resumeOffset;

        public bool Found { get; } = found;

        public ulong MaxSyncedLsn { get; } = maxSyncedLsn;

        public ulong LastLsn { get; } = lastLsn;

        /// <summary>Gets the offset behind the last intact frame.</summary>
        public long End { get; } = end;
    }

    /// <summary>
    /// Computes the checksum of a frame whose hash field is zero. It is bound to the segment and to the position in it, so
    /// that a copy of a log frame stored inside a row is never mistaken for a commit when recovery searches behind damage.
    /// </summary>
    private static uint ComputeFrameHash(ReadOnlySpan<byte> frame, ulong baseLsn, long offset)
    {
        ulong position = unchecked((baseLsn * 0x9E3779B97F4A7C15UL) ^ (ulong)offset);
        return XxHash32.Compute(frame, unchecked((uint)position ^ (uint)(position >> 32)));
    }

    /// <summary>
    /// Reads and verifies the frame at <paramref name="offset"/>. On success the caller returns <paramref name="buffer"/>,
    /// which holds the whole frame, to the pool.
    /// </summary>
    private static bool TryReadFrame(
        IStorageFile file,
        ulong baseLsn,
        long offset,
        long fileLength,
        out CommitFrame frame,
        out byte[] buffer,
        out string problem)
    {
        frame = default;
        buffer = [];
        if (fileLength - offset < CommitHeaderSize)
        {
            problem = "contains a truncated commit header";
            return false;
        }

        Span<byte> header = stackalloc byte[CommitHeaderSize];
        if (!StorageFileIO.TryReadExactly(file, offset, header))
        {
            throw new DatabaseCorruptionException($"WAL commit header at offset {offset} could not be read.");
        }

        if (!header[..4].SequenceEqual(CommitMagic))
        {
            problem = "has an invalid commit frame magic";
            return false;
        }

        frame = new CommitFrame(header);
        if (frame.PayloadLength < 0 ||
            frame.PayloadLength > int.MaxValue - CommitHeaderSize ||
            offset + frame.TotalLength > fileLength)
        {
            problem = "contains a truncated commit payload";
            return false;
        }

        byte[] rented = BufferLease.ByteArrayPool.Rent(frame.TotalLength);
        bool valid = false;
        try
        {
            Span<byte> bytes = rented.AsSpan(0, frame.TotalLength);
            if (!StorageFileIO.TryReadExactly(file, offset, bytes))
            {
                throw new DatabaseCorruptionException($"WAL commit frame at offset {offset} could not be read.");
            }

            bytes.Slice(FrameHashOffset, 4).Clear();
            if (ComputeFrameHash(bytes, baseLsn, offset) != frame.Hash)
            {
                problem = $"checksum mismatch at LSN {frame.Lsn}";
                return false;
            }

            valid = true;
            buffer = rented;
            problem = string.Empty;
            return true;
        }
        finally
        {
            if (!valid)
            {
                BufferLease.ByteArrayPool.Return(rented);
            }
        }
    }

    /// <summary>
    /// Searches <paramref name="file"/> from <paramref name="start"/> on for intact frames. With
    /// <paramref name="recoveredLsn"/> the scan stops at the first frame that replay can continue with: one whose
    /// predecessor is at or before that LSN, which proves that the bytes skipped held nothing that is still missing.
    /// </summary>
    private static FrameScan ScanFrames(IStorageFile file, ulong baseLsn, long start, long fileLength, ulong? recoveredLsn)
    {
        bool found = false;
        ulong maxSyncedLsn = 0UL;
        ulong lastLsn = 0UL;
        long end = start;
        long cursor = start;
        while (cursor >= 0L)
        {
            // Frames normally follow each other, so only search where there is none: a search reads a whole window.
            if (!TryReadFrame(file, baseLsn, cursor, fileLength, out CommitFrame frame, out byte[] buffer, out _))
            {
                cursor = StorageFileIO.IndexOf(file, cursor + 1L, fileLength, CommitMagic);
                continue;
            }

            BufferLease.ByteArrayPool.Return(buffer);
            if (frame.PrevLsn <= recoveredLsn)
            {
                return new FrameScan(cursor, true, frame.SyncedLsn, frame.Lsn, cursor + frame.TotalLength);
            }

            // Frames written in the same sync window share an older synced LSN, so keep scanning: any later frame may
            // prove that the damaged region had been synced.
            found = true;
            maxSyncedLsn = Math.Max(maxSyncedLsn, frame.SyncedLsn);
            lastLsn = Math.Max(lastLsn, frame.Lsn);
            cursor += frame.TotalLength;
            end = cursor;
        }

        return new FrameScan(-1L, found, maxSyncedLsn, lastLsn, end);
    }
}
