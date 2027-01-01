// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// A second way into a snapshot, stored behind its end: the header, the head of every table, and where each chunk and page
/// block is. An ordinary open never needs it and ignores it. A rescue open uses it to go on behind damage, so that neither
/// the start of the file nor any other single place is needed for the rest.
/// </summary>
internal sealed class SnapshotDirectory
{
    private const int FooterSize = 16;
    private const int MaxBodySize = 1 << 30;

    private readonly List<Chunk> _chunks = [];
    private readonly List<PageBlock> _pageBlocks = [];
    private readonly List<Table> _tables = [];

    public SnapshotDirectory(ReadOnlySpan<byte> header) => this.Header = header.ToArray();

    /// <summary>Gets a copy of the header at the start of the file.</summary>
    public byte[] Header { get; }

    public IReadOnlyList<Chunk> Chunks => _chunks;

    public IReadOnlyList<PageBlock> PageBlocks => _pageBlocks;

    public IReadOnlyList<Table> Tables => _tables;

    private static ReadOnlySpan<byte> FooterMagic => "NLXSNDIR"u8;

    public void AddChunk(in Chunk chunk) => _chunks.Add(chunk);

    public void AddPageBlock(in PageBlock block) => _pageBlocks.Add(block);

    public void AddTable(in Table table) => _tables.Add(table);

    public void Write(IStorageFile file, long offset)
    {
        using MemoryStream body = new();
        using (BinaryWriter writer = new(body, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(this.Header);
            writer.Write(_chunks.Count);
            foreach (Chunk chunk in _chunks)
            {
                writer.Write(chunk.FrameOffset);
                writer.Write(chunk.StoredLength);
                writer.Write(chunk.RawLength);
                writer.Write(chunk.Hash);
                writer.Write(chunk.FirstRow);
            }

            writer.Write(_pageBlocks.Count);
            foreach (PageBlock block in _pageBlocks)
            {
                writer.Write(block.Offset);
                writer.Write(block.Length);
                writer.Write(block.Hash);
                writer.Write(block.PageId);
            }

            writer.Write(_tables.Count);
            foreach (Table table in _tables)
            {
                writer.Write(table.Head.Length);
                writer.Write(table.Head);
                writer.Write(table.RowsStart);
                writer.Write(table.RowsEnd);
                writer.Write(table.FirstPageBlock);
                writer.Write(table.PageBlockCount);
                writer.Write(table.PageSlotCapacity);
            }
        }

        ReadOnlySpan<byte> bytes = body.GetBuffer().AsSpan(0, (int)body.Length);
        Span<byte> footer = stackalloc byte[FooterSize];
        BinaryPrimitives.WriteInt32LittleEndian(footer[..4], bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(footer.Slice(4, 4), XxHash32.Compute(bytes));
        FooterMagic.CopyTo(footer[8..]);
        file.WriteAt(offset, bytes);
        file.WriteAt(offset + bytes.Length, footer);
    }

    /// <summary>
    /// Reads the directory of a snapshot, or returns <see langword="null"/> when it is damaged or the snapshot was written
    /// without one.
    /// </summary>
    public static SnapshotDirectory? TryRead(IStorageFile file)
    {
        long end = file.Length - FooterSize;
        Span<byte> footer = stackalloc byte[FooterSize];
        if (end < 0L || !StorageFileIO.TryReadExactly(file, end, footer) || !footer[8..].SequenceEqual(FooterMagic))
        {
            return null;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(footer[..4]);
        if (length < SnapshotChunkWriter.HeaderSize || length > end || length > MaxBodySize)
        {
            return null;
        }

        byte[] body = new byte[length];
        if (!StorageFileIO.TryReadExactly(file, end - length, body) ||
            XxHash32.Compute(body) != BinaryPrimitives.ReadUInt32LittleEndian(footer.Slice(4, 4)))
        {
            return null;
        }

        using BinaryReader reader = new(new MemoryStream(body, writable: false));
        try
        {
            SnapshotDirectory directory = new(reader.ReadBytes(SnapshotChunkWriter.HeaderSize));
            for (int count = reader.ReadInt32(); count > 0; count--)
            {
                directory.AddChunk(new Chunk(reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadInt32()));
            }

            for (int count = reader.ReadInt32(); count > 0; count--)
            {
                directory.AddPageBlock(new PageBlock(reader.ReadInt64(), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadUInt32()));
            }

            for (int count = reader.ReadInt32(); count > 0; count--)
            {
                byte[] head = reader.ReadBytes(reader.ReadInt32());
                directory.AddTable(new Table(
                    head, reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()));
            }

            return directory;
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <param name="FrameOffset">Where the frame of the chunk starts in the file.</param>
    /// <param name="StoredLength">The bytes behind the frame header.</param>
    /// <param name="RawLength">The bytes after decompression.</param>
    /// <param name="Hash">The checksum of the decompressed bytes.</param>
    /// <param name="FirstRow">Where the first row that begins in the chunk starts, or <c>-1</c>.</param>
    internal readonly record struct Chunk(long FrameOffset, int StoredLength, int RawLength, uint Hash, int FirstRow);

    internal readonly record struct PageBlock(long Offset, int Length, uint Hash, uint PageId);

    /// <param name="Head">Everything the stream holds for the table before its rows or page list.</param>
    /// <param name="RowsStart">The position in the decompressed stream behind the head.</param>
    /// <param name="RowsEnd">The position in the decompressed stream behind the table.</param>
    /// <param name="FirstPageBlock">The index of its first entry in <see cref="PageBlocks"/>.</param>
    /// <param name="PageBlockCount">The number of its entries in <see cref="PageBlocks"/>.</param>
    /// <param name="PageSlotCapacity">The slots per page, or zero for a table that is stored row by row.</param>
    internal readonly record struct Table(
        byte[] Head,
        long RowsStart,
        long RowsEnd,
        int FirstPageBlock,
        int PageBlockCount,
        int PageSlotCapacity);
}
