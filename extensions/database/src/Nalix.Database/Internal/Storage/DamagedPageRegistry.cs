// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// The damaged snapshot blocks that were noticed since the last checkpoint. A small file keeps which ones they are, so that the
/// next open knows them without reading every page.
/// </summary>
/// <remarks>
/// The file holds the table id, the page id and the time, and neither keys nor messages. The blocks are read again at the open, so
/// a file that is out of date does no harm, and one that cannot be read or written only delays when the damage is noticed.
/// </remarks>
internal sealed class DamagedPageRegistry(IStorageDevice device, TimeProvider timeProvider, bool isReadOnly)
{
    public const string FileName = "damaged_pages.dat";

    private const uint Magic = 0x474D444EU; // "NDMG"
    private const int HeadBytes = 8;
    private const int EntryBytes = 16;
    private const int MaxEntries = 1 << 16;
    private const int IndexBlocks = -1;

    private readonly IStorageDevice _device = device;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<(TableId Table, int Page), DatabaseDamagedPage> _pages = [];
    private Dictionary<(TableId Table, int Page), DateTimeOffset> _recorded = [];
    private bool _isOpening;

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return _pages.Count == 0;
            }
        }
    }

    public IReadOnlyList<DatabaseDamagedPage> ToList()
    {
        lock (_gate)
        {
            return [.. _pages.Values];
        }
    }

    public bool TryGet(TableId table, uint? pageId, [NotNullWhen(true)] out DatabaseDamagedPage? page)
    {
        lock (_gate)
        {
            return _pages.TryGetValue(KeyOf(table, pageId), out page);
        }
    }

    /// <summary>Gets when the damage was first noticed: the recorded time if it is known from an earlier run, else now.</summary>
    public DateTimeOffset GetDetectionTime(TableId table, uint? pageId)
    {
        lock (_gate)
        {
            return _recorded.TryGetValue(KeyOf(table, pageId), out DateTimeOffset time) ? time : _timeProvider.GetUtcNow();
        }
    }

    /// <summary>Adds a block, or returns the entry that another reader added first.</summary>
    public DatabaseDamagedPage Add(TableId table, DatabaseDamagedPage page)
    {
        lock (_gate)
        {
            (TableId, int) key = KeyOf(table, page.PageId);
            if (_pages.TryGetValue(key, out DatabaseDamagedPage? existing))
            {
                return existing;
            }

            _pages.Add(key, page);
            this.Save();
            return page;
        }
    }

    /// <summary>Forgets all blocks, because a checkpoint has just read or replaced each of them.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_pages.Count > 0)
            {
                _pages.Clear();
                this.Save();
            }
        }
    }

    /// <summary>
    /// Loads the record of the last run. Nothing is written until <see cref="EndOpen"/>, because the open can read blocks of a
    /// snapshot that it then does not use.
    /// </summary>
    public void BeginOpen()
    {
        lock (_gate)
        {
            _isOpening = true;
            _recorded = this.Load();
        }
    }

    /// <summary>Reads the recorded blocks again with <paramref name="recheck"/> and keeps those that are still damaged.</summary>
    public void EndOpen(Action<TableId, uint?> recheck)
    {
        lock (_gate)
        {
            _pages.Clear();
        }

        foreach ((TableId table, int page) in _recorded.Keys)
        {
            recheck(table, page == IndexBlocks ? null : (uint)page);
        }

        lock (_gate)
        {
            _isOpening = false;
            if (_recorded.Count > 0)
            {
                this.Save();
                _recorded = [];
            }
        }
    }

    private static (TableId Table, int Page) KeyOf(TableId table, uint? pageId) => (table, pageId is { } id ? (int)id : IndexBlocks);

    private void Save()
    {
        if (isReadOnly || _isOpening)
        {
            return;
        }

        try
        {
            if (_pages.Count == 0)
            {
                if (_device.FileExists(FileName))
                {
                    _device.DeleteFile(FileName);
                }

                return;
            }

            int count = Math.Min(_pages.Count, MaxEntries);
            byte[] image = new byte[HeadBytes + (count * EntryBytes) + sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(image, Magic);
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(4), count);
            int position = HeadBytes;
            foreach (((TableId table, int page), DatabaseDamagedPage damage) in _pages.Take(count))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(position), table.Value);
                BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(position + 4), page);
                BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(position + 8), damage.DetectedAt.UtcTicks);
                position += EntryBytes;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(position), XxHash32.Compute(image.AsSpan(0, position)));
            using IStorageFile file = _device.OpenFile(FileName, writable: true, truncate: true);
            file.WriteAt(0L, image);
            file.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (IsIgnorable(ex))
        {
        }
    }

    private Dictionary<(TableId Table, int Page), DateTimeOffset> Load()
    {
        Dictionary<(TableId Table, int Page), DateTimeOffset> recorded = [];
        try
        {
            if (isReadOnly || !_device.FileExists(FileName))
            {
                return recorded;
            }

            using IStorageFile file = _device.OpenFile(FileName, writable: false);
            long entryBytes = file.Length - HeadBytes - sizeof(uint);
            if (entryBytes <= 0L || entryBytes % EntryBytes != 0L || entryBytes > (long)MaxEntries * EntryBytes)
            {
                return recorded;
            }

            byte[] image = new byte[file.Length];
            int end = image.Length - sizeof(uint);
            if (file.ReadAt(0L, image) != image.Length ||
                BinaryPrimitives.ReadUInt32LittleEndian(image) != Magic ||
                BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(4)) != entryBytes / EntryBytes ||
                BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(end)) != XxHash32.Compute(image.AsSpan(0, end)))
            {
                return recorded;
            }

            for (int position = HeadBytes; position < end; position += EntryBytes)
            {
                TableId table = new(BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(position)));
                int page = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(position + 4));
                long ticks = BinaryPrimitives.ReadInt64LittleEndian(image.AsSpan(position + 8));
                if (ticks >= 0L && ticks <= DateTimeOffset.MaxValue.UtcTicks)
                {
                    recorded[(table, page)] = new DateTimeOffset(ticks, TimeSpan.Zero);
                }
            }
        }
        catch (Exception ex) when (IsIgnorable(ex))
        {
            recorded.Clear();
        }

        return recorded;
    }

    private static bool IsIgnorable(Exception exception)
        => exception is IOException or UnauthorizedAccessException || RescueRecorder.IsDamage(exception);
}
