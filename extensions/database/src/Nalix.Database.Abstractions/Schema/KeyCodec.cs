// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Computes the exact binary byte count required to serialize an index or primary key value.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <param name="key">The key value to measure.</param>
/// <returns>The exact number of bytes written by <see cref="KeyWriter{TKey}"/>.</returns>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate int KeySizeSelector<TKey>(in TKey key);

/// <summary>
/// Serializes an index or primary key value into a <see cref="DataWriter"/>.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <param name="writer">The destination binary writer.</param>
/// <param name="key">The key value to serialize.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate void KeyWriter<TKey>(ref DataWriter writer, in TKey key);

/// <summary>
/// Deserializes an index or primary key value from a <see cref="DataReader"/>.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <param name="reader">The source binary reader.</param>
/// <returns>The decoded key value.</returns>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate TKey KeyReader<TKey>(ref DataReader reader);

/// <summary>
/// Compile-time generated AOT-safe binary codec for a primary key or secondary index key type.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <remarks>Infrastructure type used by source-generated table codecs and on-disk indexes; not intended for direct use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class KeyCodec<TKey>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="KeyCodec{TKey}"/> class.
    /// </summary>
    /// <param name="getSize">Computes exact serialized byte length of a key.</param>
    /// <param name="write">Writes a key to a <see cref="DataWriter"/>.</param>
    /// <param name="read">Reads a key from a <see cref="DataReader"/>.</param>
    /// <param name="writeCanonicalHash">
    /// Optional writer that emits canonicalized bytes (for example normalizing <c>-0.0</c>, <c>NaN</c>, and decimal scale)
    /// for stable hash computation. Defaults to <paramref name="write"/> when <see langword="null"/>.
    /// </param>
    public KeyCodec(
        KeySizeSelector<TKey> getSize,
        KeyWriter<TKey> write,
        KeyReader<TKey> read,
        KeyWriter<TKey>? writeCanonicalHash = null)
    {
        ArgumentNullException.ThrowIfNull(getSize);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(read);

        this.GetSize = getSize;
        this.Write = write;
        this.Read = read;
        this.WriteCanonicalHash = writeCanonicalHash ?? write;
    }

    /// <summary>Gets the key size delegate.</summary>
    public KeySizeSelector<TKey> GetSize { get; }

    /// <summary>Gets the key write delegate.</summary>
    public KeyWriter<TKey> Write { get; }

    /// <summary>Gets the key read delegate.</summary>
    public KeyReader<TKey> Read { get; }

    /// <summary>Gets the canonical key write delegate used for stable hash computation.</summary>
    public KeyWriter<TKey> WriteCanonicalHash { get; }
}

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

internal interface IDiskAddressStream
{
    bool TryGetNext(out RowAddress address);
}

internal interface IOrderedDiskAddressStream<TColumn>
{
    bool TryGetNext(out TColumn key, out RowAddress address);
}

internal sealed class FilteredNullAddressStream(RowAddress[] addresses, HashSet<RowAddress>? removed) : IDiskAddressStream
{
    private int _index;

    public bool TryGetNext(out RowAddress address)
    {
        while (_index < addresses.Length)
        {
            RowAddress candidate = addresses[_index++];
            if (removed is null || !removed.Contains(candidate))
            {
                address = candidate;
                return true;
            }
        }

        address = RowAddress.Null;
        return false;
    }
}
