// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Globalization;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Files;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Options;
using Nalix.Environment.Memory;
using Nalix.Framework.Memory.Pools;

namespace Nalix.Database.Files;

/// <summary>
/// Durable, content-addressed external file and large-blob store backed by <see cref="IStorageDevice"/>,
/// keeping only lightweight metadata in <see cref="StoredFileRow"/> while storing payload bytes outside RAM and WAL.
/// </summary>
public sealed class DatabaseFileStore
{
    private const string SpoolNamePrefix = "spool_";
    private const string SpoolNameSuffix = ".tmp";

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
    public int Count => _dataSource.ReadNested(0, static (snapshot, _) => snapshot.Count<BlobId, StoredFileRow>());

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
        string tempName = string.Create(CultureInfo.InvariantCulture, $"{SpoolNamePrefix}{id:X16}{SpoolNameSuffix}");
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
        => !id.IsEmpty && this.TryGetInfo(id, out _) && _device.FileExists(BlobFile.GetName(id));

    /// <summary>
    /// Attempts to retrieve metadata for the stored file identified by <paramref name="id"/>.
    /// </summary>
    public bool TryGetInfo(BlobId id, out StoredFileRow info)
    {
        (bool found, info) = _dataSource.ReadNested(id, static (snapshot, key) =>
        {
            bool found = snapshot.TryFindByKey(key, out StoredFileRow row);
            return (found, row);
        });
        return found;
    }

    /// <summary>
    /// Reads and checksum-verifies the entire uncompressed file payload into a pooled <see cref="BufferLease"/>.
    /// Caller must dispose the returned lease.
    /// </summary>
    /// <param name="id">The file identifier.</param>
    /// <returns>An owned <see cref="BufferLease"/> containing the exact uncompressed file bytes.</returns>
    public BufferLease ReadLease(BlobId id)
    {
        ObjectDisposedException.ThrowIf(_dataSource.IsDisposed, _dataSource);

        using BlobFile blob = BlobFile.Open(_device, id);
        if (blob.Length > int.MaxValue)
        {
            throw new InvalidOperationException($"Blob '{id}' exceeds single-lease capacity; use ReadRange instead.");
        }

        int length = (int)blob.Length;
        BufferLease lease = BufferLease.Rent(length);
        try
        {
            blob.ReadAll(lease.SpanFull[..length]);
            lease.CommitLength(length);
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
        if (destination.IsEmpty && !id.IsEmpty)
        {
            return 0;
        }

        using BlobFile blob = BlobFile.Open(_device, id);
        return blob.ReadRange(offset, destination);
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
            bool removed = _dataSource.ExecuteNested(id, static (tx, key) => tx.Table<BlobId, StoredFileRow>().Delete(key));
            string fileName = BlobFile.GetName(id);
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
    {
        int reclaimed;
        using (_dataSource.EnterExclusive())
        {
            HashSet<BlobId> referenced = _dataSource.CollectReferencedBlobs(except: StoredFileRow.Schema.Id);
            reclaimed = this.DeleteUnreferencedRows(referenced, gracePeriod);
            reclaimed += this.DeleteFilesWithoutRow(referenced, includeSpools: gracePeriod <= TimeSpan.Zero);
        }

        _dataSource.PublishCommittedDeltas();
        return reclaimed;
    }

    internal void ReleaseSpool(string tempFileName) => _activeSpools.TryRemove(tempFileName, out _);

    internal void CleanTempSpools()
    {
        IReadOnlyList<string> files = _device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (IsSpoolName(name))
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
            string finalName = BlobFile.GetName(blobId);
            if (_device.FileExists(finalName) && this.TryGetInfo(blobId, out StoredFileRow existing))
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
            StoredFileRow file = new()
            {
                Id = blobId,
                SizeBytes = rawBytes,
                StoredSizeBytes = storedBytes,
                IsCompressed = isCompressed,
                CreatedAtUnixMs = nowMs,
                LastReferencedAtUnixMs = nowMs,
                Name = name
            };
            _ = _dataSource.ExecuteNested(file, static (tx, row) => AddOrTouch(tx, row));
        }
    }

    private static bool IsSpoolName(string name)
        => name.StartsWith(SpoolNamePrefix, StringComparison.Ordinal) && name.EndsWith(SpoolNameSuffix, StringComparison.Ordinal);

    /// <returns><see langword="true"/> when the file is new.</returns>
    private static bool AddOrTouch(DatabaseTransaction transaction, StoredFileRow file)
    {
        TableSet<BlobId, StoredFileRow> files = transaction.Table<BlobId, StoredFileRow>();
        if (!files.TryFindByKey(file.Id, out StoredFileRow existing))
        {
            _ = files.Insert(file);
            return true;
        }

        existing.LastReferencedAtUnixMs = file.LastReferencedAtUnixMs;
        if (string.IsNullOrEmpty(existing.Name) && !string.IsNullOrEmpty(file.Name))
        {
            existing.Name = file.Name;
        }

        _ = files.Update(in existing);
        return false;
    }

    private int DeleteUnreferencedRows(HashSet<BlobId> referenced, TimeSpan gracePeriod)
    {
        long cutoffMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - (long)Math.Max(0.0, gracePeriod.TotalMilliseconds);
        List<BlobId> orphans = ListPool<BlobId>.Instance.Rent();
        try
        {
            _ = _dataSource.ReadNested((orphans, referenced, cutoffMs), static (snapshot, state) =>
            {
                foreach (StoredFileRow row in snapshot.Scan<BlobId, StoredFileRow>())
                {
                    if (!state.referenced.Contains(row.Id) && row.LastReferencedAtUnixMs <= state.cutoffMs)
                    {
                        state.orphans.Add(row.Id);
                    }
                }

                return 0;
            });
            if (orphans.Count == 0)
            {
                return 0;
            }

            _ = _dataSource.ExecuteTransactionCore(orphans, static (tx, ids) =>
            {
                TableSet<BlobId, StoredFileRow> files = tx.Table<BlobId, StoredFileRow>();
                for (int i = 0; i < ids.Count; i++)
                {
                    _ = files.Delete(ids[i]);
                }

                return 0;
            }, deferDiskFlush: false, out _);

            for (int i = 0; i < orphans.Count; i++)
            {
                string fileName = BlobFile.GetName(orphans[i]);
                if (_device.FileExists(fileName))
                {
                    _device.DeleteFile(fileName);
                }
            }

            return orphans.Count;
        }
        finally
        {
            ListPool<BlobId>.Instance.Return(orphans);
        }
    }

    private int DeleteFilesWithoutRow(HashSet<BlobId> referenced, bool includeSpools)
    {
        int deleted = 0;
        IReadOnlyList<string> fileNames = _device.ListFiles();
        for (int i = 0; i < fileNames.Count; i++)
        {
            string fileName = fileNames[i];
            if (BlobFile.TryParseName(fileName, out BlobId id))
            {
                if (!referenced.Contains(id) && !this.TryGetInfo(id, out _))
                {
                    _device.DeleteFile(fileName);
                    deleted++;
                }
            }
            else if (includeSpools && IsSpoolName(fileName) && !_activeSpools.ContainsKey(fileName))
            {
                try
                {
                    _device.DeleteFile(fileName);
                    deleted++;
                }
                catch (IOException)
                {
                    // Another process's upload may hold an exclusive handle on its temp spool.
                }
            }
        }

        return deleted;
    }
}
