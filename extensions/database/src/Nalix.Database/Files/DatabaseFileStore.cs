// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Options;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Files;

/// <summary>
/// Durable, content-addressed external file and large-blob store backed by <see cref="IStorageDevice"/>,
/// keeping only lightweight metadata in <see cref="StoredFileRow"/> while storing payload bytes outside RAM and WAL.
/// </summary>
public sealed class DatabaseFileStore
{
    private readonly DatabaseDataSource _dataSource;
    private readonly IStorageDevice _device;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, byte> _activeSpools = new(StringComparer.Ordinal);
    private long _nextSpoolId;

    internal DatabaseFileStore(
        DatabaseDataSource dataSource,
        IStorageDevice device,
        TimeProvider timeProvider)
    {
        _dataSource = dataSource;
        _device = device;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Gets the number of stored external files tracked in <see cref="StoredFileRow"/>.
    /// </summary>
    public int Count => _dataSource.ReadFileMetadataCount();

    /// <summary>
    /// Stores <paramref name="content"/> as a deduplicated content-addressed external file and returns its <see cref="BlobId"/>.
    /// </summary>
    /// <param name="content">The raw payload bytes.</param>
    /// <param name="name">Optional logical file name.</param>
    /// <param name="compress">Whether to compress 64 KiB chunks with Nalix LZ4.</param>
    /// <returns>The SHA-256 content identifier.</returns>
    public BlobId Put(ReadOnlySpan<byte> content, string name = "", bool compress = true)
    {
        if (_dataSource.IsReadLockHeld)
        {
            throw new InvalidOperationException("Cannot store external files while holding a read snapshot lock.");
        }

        using DatabaseFileSpool spool = this.BeginUpload(name, compress && content.Length >= 128);
        spool.Write(content);
        return spool.Commit();
    }

    /// <summary>
    /// Begins a streaming upload session to store a large file without holding the entire payload in RAM.
    /// </summary>
    /// <param name="name">Optional logical file name.</param>
    /// <param name="compress">Whether to compress 64 KiB chunks with Nalix LZ4.</param>
    /// <returns>An active <see cref="DatabaseFileSpool"/> writer.</returns>
    public DatabaseFileSpool BeginUpload(string name = "", bool compress = true)
    {
        ObjectDisposedException.ThrowIf(_dataSource.IsDisposed, _dataSource);
        if (_dataSource.IsReadLockHeld)
        {
            throw new InvalidOperationException("Cannot begin external file upload while holding a read snapshot lock.");
        }

        long id = Interlocked.Increment(ref _nextSpoolId);
        string tempName = string.Format(CultureInfo.InvariantCulture, "spool_{0:X16}.tmp", id);
        bool flushToDisk = _dataSource.Options.SyncMode != WalSyncMode.Disabled;
        _activeSpools[tempName] = 0;
        try
        {
            return new DatabaseFileSpool(this, _device, tempName, name ?? string.Empty, compress, flushToDisk);
        }
        catch
        {
            this.ReleaseSpool(tempName);
            throw;
        }
    }

    /// <summary>
    /// Determines whether an external file with identifier <paramref name="id"/> exists.
    /// </summary>
    public bool Exists(BlobId id)
        => !id.IsEmpty && _dataSource.TryGetStoredFileRow(id, out _) && _device.FileExists(GetBlobFileName(id));

    /// <summary>
    /// Attempts to retrieve metadata for the stored file identified by <paramref name="id"/>.
    /// </summary>
    public bool TryGetInfo(BlobId id, out StoredFileRow info)
        => _dataSource.TryGetStoredFileRow(id, out info);

    /// <summary>
    /// Reads and checksum-verifies the entire uncompressed file payload into a pooled <see cref="BufferLease"/>.
    /// Caller must dispose the returned lease.
    /// </summary>
    /// <param name="id">The file identifier.</param>
    /// <returns>An owned <see cref="BufferLease"/> containing the exact uncompressed file bytes.</returns>
    public BufferLease ReadLease(BlobId id)
    {
        ObjectDisposedException.ThrowIf(_dataSource.IsDisposed, _dataSource);
        if (id.IsEmpty)
        {
            throw new FileNotFoundException("Blob identifier cannot be empty.");
        }

        string fileName = GetBlobFileName(id);
        if (!_device.FileExists(fileName))
        {
            throw new FileNotFoundException($"Stored blob '{id}' was not found.", fileName);
        }

        using IStorageFile file = _device.OpenFile(fileName, writable: false);
        ReadHeader(file, fileName, out bool isCompressed, out long rawLength, out uint expectedHash, out int chunkCount);

        if (rawLength > int.MaxValue)
        {
            throw new InvalidOperationException($"Blob '{id}' exceeds single-lease capacity; use ReadRange instead.");
        }

        int totalLen = (int)rawLength;
        BufferLease lease = BufferLease.Rent(totalLen);
        try
        {
            if (totalLen == 0)
            {
                lease.CommitLength(0);
                return lease;
            }

            Span<byte> dest = lease.SpanFull[..totalLen];
            uint chainHash = 2166136261U;

            if (!isCompressed)
            {
                if (file.ReadAt(DatabaseFileSpool.HeaderSize, dest) != totalLen)
                {
                    throw new DatabaseCorruptionException($"Blob '{fileName}' has truncated raw payload.");
                }

                chainHash = XxHash32.Compute(dest, chainHash);
            }
            else
            {
                long cursor = DatabaseFileSpool.HeaderSize;
                int written = 0;
                byte[] compBuf = BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(DatabaseFileSpool.ChunkSize));
                try
                {
                    for (int c = 0; c < chunkCount; c++)
                    {
                        _ = Lz4ChunkCodec.TryReadChunkHeader(
                            file,
                            fileName,
                            ref cursor,
                            out int storedLen,
                            out int chunkRawLen,
                            out uint chunkHash);

                        if (storedLen <= 0 ||
                            chunkRawLen <= 0 ||
                            chunkRawLen > DatabaseFileSpool.ChunkSize ||
                            storedLen > compBuf.Length ||
                            chunkRawLen > totalLen - written)
                        {
                            throw new DatabaseCorruptionException($"Blob '{fileName}' has invalid chunk dimensions.");
                        }

                        Span<byte> chunkOut = dest.Slice(written, chunkRawLen);
                        Lz4ChunkCodec.DecompressAndVerify(
                            file,
                            fileName,
                            cursor,
                            storedLen,
                            chunkRawLen,
                            chunkHash,
                            chunkOut,
                            compBuf);

                        chainHash = XxHash32.Compute(chunkOut, chainHash);
                        cursor += storedLen;
                        written += chunkRawLen;
                    }
                }
                finally
                {
                    BufferLease.ByteArrayPool.Return(compBuf);
                }

                if (written != totalLen)
                {
                    throw new DatabaseCorruptionException($"Blob '{fileName}' decoded length mismatch.");
                }
            }

            if (chainHash != expectedHash)
            {
                throw new DatabaseCorruptionException($"Blob '{fileName}' failed overall XxHash32 verification.");
            }

            lease.CommitLength(totalLen);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads the entire stored file payload into <paramref name="destination"/> and returns bytes written.
    /// </summary>
    public int Read(BlobId id, Span<byte> destination)
    {
        using BufferLease lease = this.ReadLease(id);
        if (lease.Length > destination.Length)
        {
            throw new ArgumentException(
                $"Destination span ({destination.Length} B) is smaller than blob length ({lease.Length} B).",
                nameof(destination));
        }

        lease.Span.CopyTo(destination);
        return lease.Length;
    }

    /// <summary>
    /// Reads up to <paramref name="destination"/> length bytes starting at <paramref name="offset"/> without loading
    /// the entire file into RAM.
    /// </summary>
    public int ReadRange(BlobId id, long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_dataSource.IsDisposed, _dataSource);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (id.IsEmpty)
        {
            throw new FileNotFoundException("Blob identifier cannot be empty.");
        }

        if (destination.IsEmpty)
        {
            return 0;
        }

        string fileName = GetBlobFileName(id);
        if (!_device.FileExists(fileName))
        {
            throw new FileNotFoundException($"Stored blob '{id}' was not found.", fileName);
        }

        using IStorageFile file = _device.OpenFile(fileName, writable: false);
        ReadHeader(file, fileName, out bool isCompressed, out long rawLength, out _, out int chunkCount);

        if (offset >= rawLength)
        {
            return 0;
        }

        int toRead = (int)Math.Min(destination.Length, rawLength - offset);
        if (!isCompressed)
        {
            int actual = file.ReadAt(DatabaseFileSpool.HeaderSize + offset, destination[..toRead]);
            if (actual != toRead)
            {
                throw new DatabaseCorruptionException($"Blob '{fileName}' has truncated raw payload.");
            }

            return actual;
        }

        long cursor = DatabaseFileSpool.HeaderSize;
        long logicalPos = 0L;
        int copied = 0;
        long rangeEnd = offset + toRead;
        byte[] rawBuf = BufferLease.ByteArrayPool.Rent(DatabaseFileSpool.ChunkSize);
        byte[] compBuf = BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(DatabaseFileSpool.ChunkSize));
        try
        {
            for (int c = 0; c < chunkCount && logicalPos < rangeEnd; c++)
            {
                _ = Lz4ChunkCodec.TryReadChunkHeader(
                    file,
                    fileName,
                    ref cursor,
                    out int storedLen,
                    out int chunkRawLen,
                    out uint chunkHash);

                if (storedLen <= 0 ||
                    chunkRawLen <= 0 ||
                    chunkRawLen > DatabaseFileSpool.ChunkSize ||
                    storedLen > compBuf.Length ||
                    chunkRawLen > rawLength - logicalPos)
                {
                    throw new DatabaseCorruptionException($"Blob '{fileName}' has invalid chunk dimensions.");
                }

                long chunkEnd = logicalPos + chunkRawLen;
                if (chunkEnd <= offset)
                {
                    cursor += storedLen;
                    logicalPos = chunkEnd;
                    continue;
                }

                Lz4ChunkCodec.DecompressAndVerify(
                    file,
                    fileName,
                    cursor,
                    storedLen,
                    chunkRawLen,
                    chunkHash,
                    rawBuf,
                    compBuf);

                ReadOnlySpan<byte> chunkSpan = rawBuf.AsSpan(0, chunkRawLen);

                int sliceStart = (int)Math.Max(0L, offset - logicalPos);
                int sliceEnd = (int)Math.Min(chunkRawLen, rangeEnd - logicalPos);
                int copyLen = sliceEnd - sliceStart;
                chunkSpan.Slice(sliceStart, copyLen).CopyTo(destination.Slice(copied, copyLen));

                copied += copyLen;
                cursor += storedLen;
                logicalPos = chunkEnd;
            }

            if (copied != toRead)
            {
                throw new DatabaseCorruptionException($"Blob '{fileName}' has truncated compressed payload.");
            }

            return copied;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rawBuf);
            BufferLease.ByteArrayPool.Return(compBuf);
        }
    }

    /// <summary>
    /// Deletes the stored file metadata and underlying <c>blob_*.bin</c> file for <paramref name="id"/>.
    /// </summary>
    public bool Delete(BlobId id)
    {
        if (_dataSource.IsAnyStateLockHeld)
        {
            throw new InvalidOperationException("Cannot delete external files while holding a database state lock.");
        }

        if (id.IsEmpty)
        {
            return false;
        }

        lock (_dataSource.IoGate)
        {
            bool removed = _dataSource.DeleteStoredFileRow(id);
            string fileName = GetBlobFileName(id);
            if (_device.FileExists(fileName))
            {
                _device.DeleteFile(fileName);
                return true;
            }

            return removed;
        }
    }

    /// <summary>
    /// Scans all registered tables for live <see cref="BlobId"/> references and deletes unreferenced external files
    /// older than <paramref name="gracePeriod"/>.
    /// </summary>
    /// <param name="gracePeriod">Minimum age since last reference before an orphaned blob is deleted.</param>
    /// <returns>The number of orphaned files reclaimed.</returns>
    public int ReclaimOrphanedFiles(TimeSpan gracePeriod = default)
        => _dataSource.ReclaimOrphanedFilesCore(gracePeriod);

    internal bool IsSpoolActive(string tempFileName) => _activeSpools.ContainsKey(tempFileName);

    internal void ReleaseSpool(string tempFileName) => _activeSpools.TryRemove(tempFileName, out _);

    internal void CleanTempSpools()
    {
        IReadOnlyList<string> files = _device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (name.StartsWith("spool_", StringComparison.Ordinal) &&
                name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                _ = StorageFileIO.TryDeleteFile(_device, name);
            }
        }
    }

    internal void CompleteSpool(
        string tempFileName,
        BlobId blobId,
        long rawBytes,
        long storedBytes,
        bool isCompressed,
        string name)
    {
        lock (_dataSource.IoGate)
        {
            string finalName = GetBlobFileName(blobId);
            if (_device.FileExists(finalName) && _dataSource.TryGetStoredFileRow(blobId, out StoredFileRow existing))
            {
                _device.DeleteFile(tempFileName);
                storedBytes = existing.StoredSizeBytes;
                isCompressed = existing.IsCompressed;
            }
            else
            {
                _device.MoveFile(tempFileName, finalName, overwrite: true);
            }

            long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            _dataSource.UpsertStoredFileRow(blobId, rawBytes, storedBytes, isCompressed, nowMs, name);
        }
    }

    internal static string GetBlobFileName(BlobId id)
        => $"blob_{id.ToHexString()}.bin";

    private static void ReadHeader(
        IStorageFile file,
        string fileName,
        out bool isCompressed,
        out long rawLength,
        out uint expectedHash,
        out int chunkCount)
    {
        if (file.Length < DatabaseFileSpool.HeaderSize)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' has a truncated header.");
        }

        Span<byte> hdr = stackalloc byte[DatabaseFileSpool.HeaderSize];
        if (file.ReadAt(0L, hdr) != DatabaseFileSpool.HeaderSize ||
            !hdr[..6].SequenceEqual(DatabaseFileSpool.FileMagic) ||
            hdr[6] != DatabaseFileSpool.FormatVersion)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' has an invalid header.");
        }

        isCompressed = (hdr[7] & DatabaseFileSpool.FlagCompressedChunked) != 0;
        rawLength = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(8, 8));
        expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
        chunkCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(20, 4));

        if (rawLength < 0L ||
            rawLength > long.MaxValue - DatabaseFileSpool.HeaderSize ||
            chunkCount < 0)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' contains invalid metadata.");
        }

        if (!isCompressed && DatabaseFileSpool.HeaderSize + rawLength > file.Length)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' has truncated raw payload.");
        }
    }
}
