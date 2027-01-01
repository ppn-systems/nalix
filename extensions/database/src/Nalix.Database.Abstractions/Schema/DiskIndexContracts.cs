// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Provides verified random-access reads of immutable snapshot blocks for on-disk Tiered indexes
/// along with resident-memory cache accounting.
/// </summary>
/// <remarks>Infrastructure contract used by <c>Nalix.Database</c>; not intended for direct use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IDiskBlockReader
{
    /// <summary>
    /// Reads and verifies one snapshot block into a pooled buffer that the caller must return to
    /// <see cref="BufferLease.ByteArrayPool"/>.
    /// </summary>
    /// <param name="offset">The byte offset inside the snapshot file.</param>
    /// <param name="length">The block payload length in bytes.</param>
    /// <param name="expectedHash">The expected <c>XxHash32</c> checksum of the block bytes.</param>
    /// <returns>A pooled buffer whose first <paramref name="length"/> bytes contain the verified block.</returns>
    byte[] RentBlock(long offset, int length, uint expectedHash);

    /// <summary>
    /// Verifies the checksum of a snapshot block without retaining its bytes.
    /// </summary>
    /// <param name="offset">The byte offset inside the snapshot file.</param>
    /// <param name="length">The block payload length in bytes.</param>
    /// <param name="expectedHash">The expected <c>XxHash32</c> checksum of the block bytes.</param>
    void VerifyBlock(long offset, int length, uint expectedHash);

    /// <summary>
    /// Reports a change in bytes held by cached on-disk index leaf blocks.
    /// </summary>
    /// <param name="deltaBytes">The positive or negative byte delta.</param>
    void ReportCacheBytes(long deltaBytes);

    /// <summary>
    /// Gets the maximum bytes allowed for cached on-disk index leaves under the current tiered budget.
    /// </summary>
    long CacheBudgetBytes { get; }
}

/// <summary>
/// Writes index leaf blocks and directory metadata into a snapshot stream.
/// </summary>
/// <remarks>Infrastructure contract used by <c>Nalix.Database</c>; not intended for direct use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IDiskIndexWriter
{
    /// <summary>
    /// Gets a value indicating whether LZ4 compression is enabled for blocks.
    /// </summary>
    bool Compress { get; }

    /// <summary>
    /// Appends one opaque checksummed block to the snapshot and returns its file offset and <c>XxHash32</c> checksum.
    /// </summary>
    /// <param name="block">The raw block payload to store.</param>
    /// <param name="hash">Receives the block's <c>XxHash32</c> checksum.</param>
    /// <returns>The byte offset of the stored block inside the snapshot file.</returns>
    long AppendBlock(ReadOnlySpan<byte> block, out uint hash);

    /// <summary>
    /// Writes directory bytes to the sequential checksummed snapshot stream.
    /// </summary>
    /// <param name="bytes">The directory bytes to write.</param>
    void WriteDirectoryBytes(ReadOnlySpan<byte> bytes);
}

/// <summary>
/// Reads index directory bytes from the sequential checksummed snapshot stream.
/// </summary>
/// <remarks>Infrastructure contract used by <c>Nalix.Database</c>; not intended for direct use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IDiskIndexReader
{
    /// <summary>
    /// Reads exactly <paramref name="destination"/> bytes from the sequential snapshot stream.
    /// </summary>
    /// <param name="destination">The buffer to fill.</param>
    void ReadDirectoryBytes(Span<byte> destination);
}

/// <summary>
/// Opaque handle describing newly written on-disk index blocks awaiting adoption once a snapshot commits.
/// </summary>
/// <remarks>Infrastructure type used by <c>Nalix.Database</c>; not intended for direct use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DiskIndexPendingHandle
{
    internal DiskIndexPendingHandle(object state) => this.State = state;

    internal object State { get; }
}
