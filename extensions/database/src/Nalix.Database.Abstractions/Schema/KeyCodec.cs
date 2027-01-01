// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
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
