// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Storage;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// Adapts a <see cref="SnapshotPageSource"/> and <see cref="TieredStorageManager"/> to <see cref="IDiskBlockReader"/>
/// for on-disk Tiered indexes.
/// </summary>
internal sealed class SnapshotDiskBlockReader(SnapshotPageSource source, TieredStorageManager manager) : IDiskBlockReader
{
    private const long DefaultUnbudgetedCacheBytes = 1L << 20;

    private readonly SnapshotPageSource _source = source;
    private readonly TieredStorageManager _manager = manager;

    public long CacheBudgetBytes => _manager.BudgetBytes > 0L ? _manager.BudgetBytes : DefaultUnbudgetedCacheBytes;

    public byte[] RentBlock(long offset, int length, uint expectedHash)
        => _source.RentBlock(offset, length, expectedHash);

    public void VerifyBlock(long offset, int length, uint expectedHash)
        => _source.VerifyBlock(offset, length, expectedHash);

    public void ReportCacheBytes(long deltaBytes)
    {
        _manager.AddResidentBytes(deltaBytes);
        if (deltaBytes > 0L)
        {
            _manager.TrimWhileReading();
        }
    }
}

internal sealed class SnapshotDiskIndexWriter(SnapshotChunkWriter writer) : IDiskIndexWriter
{
    private readonly SnapshotChunkWriter _writer = writer;

    public bool Compress => _writer.Compress;

    public long AppendBlock(ReadOnlySpan<byte> block, out uint hash)
        => _writer.AppendBlock(block, out hash);

    public void WriteDirectoryBytes(ReadOnlySpan<byte> bytes)
        => _writer.WriteBytes(bytes);
}

internal sealed class SnapshotDiskIndexReader(SnapshotChunkReader reader) : IDiskIndexReader
{
    private readonly SnapshotChunkReader _reader = reader;

    public void ReadDirectoryBytes(Span<byte> destination)
        => _reader.ReadExact(destination);
}
