// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Serialization;

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Content-addressed 256-bit (SHA-256) identifier referencing an external file or large blob in <c>DatabaseFileStore</c>,
/// backed directly by Nalix's <see cref="Bytes32"/> primitive.
/// </summary>
[DebuggerDisplay("{ToString()}")]
[StructLayout(LayoutKind.Sequential)]
[SerializePackable(SerializeLayout.Explicit)]
public readonly struct BlobId : IEquatable<BlobId>, IComparable<BlobId>, IFixedSizeSerializable
{
    /// <summary>
    /// Exact byte length of a serialized <see cref="BlobId"/>.
    /// </summary>
    public const int ByteLength = Bytes32.Size;

    static int IFixedSizeSerializable.Size => Bytes32.Size;

    [SerializeOrder(0)]
    private readonly Bytes32 _value;

    /// <summary>
    /// Gets an empty all-zero <see cref="BlobId"/>.
    /// </summary>
    public static BlobId Empty => default;

    /// <summary>
    /// Gets the underlying <see cref="Bytes32"/> digest value.
    /// </summary>
    [SerializeIgnore]
    public Bytes32 Value => _value;

    /// <summary>
    /// Gets a value indicating whether this identifier is all zeros.
    /// </summary>
    [SerializeIgnore]
    public bool IsEmpty => _value.IsZero;

    /// <summary>
    /// Initializes a new <see cref="BlobId"/> from a <see cref="Bytes32"/> digest.
    /// </summary>
    /// <param name="value">The 32-byte digest.</param>
    public BlobId(Bytes32 value) => _value = value;

    /// <summary>
    /// Initializes a new <see cref="BlobId"/> from an exact 32-byte digest span.
    /// </summary>
    /// <param name="bytes">The 32-byte SHA-256 digest.</param>
    public BlobId(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != ByteLength)
        {
            throw new ArgumentException($"BlobId requires exactly {ByteLength} bytes.", nameof(bytes));
        }

        _value = new Bytes32(bytes);
    }

    /// <summary>
    /// Returns a read-only span covering the 32-byte digest.
    /// </summary>
    public ReadOnlySpan<byte> AsSpan() => _value.AsSpan();

    /// <summary>
    /// Creates a <see cref="BlobId"/> from a 32-byte digest span.
    /// </summary>
    /// <param name="bytes">The 32-byte SHA-256 digest.</param>
    /// <returns>The constructed <see cref="BlobId"/>.</returns>
    public static BlobId FromBytes(ReadOnlySpan<byte> bytes) => new(bytes);

    /// <summary>
    /// Creates a <see cref="BlobId"/> from a <see cref="Bytes32"/> value.
    /// </summary>
    /// <param name="value">The 32-byte digest.</param>
    /// <returns>The constructed <see cref="BlobId"/>.</returns>
    public static BlobId FromBytes32(Bytes32 value) => new(value);

    /// <summary>
    /// Returns the underlying <see cref="Bytes32"/> digest.
    /// </summary>
    /// <returns>The underlying <see cref="Bytes32"/>.</returns>
    public Bytes32 ToBytes32() => _value;

    /// <summary>
    /// Writes the 32-byte digest into <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">The destination span (at least 32 bytes).</param>
    public void WriteBytes(Span<byte> destination) => _value.WriteTo(destination);

    /// <summary>
    /// Attempts to write the 32-byte digest into <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">The destination span.</param>
    /// <returns><see langword="true"/> if written; otherwise, <see langword="false"/>.</returns>
    public bool TryWriteBytes(Span<byte> destination) => _value.TryWriteTo(destination);

    /// <summary>
    /// Converts this identifier to a newly allocated 32-byte array.
    /// </summary>
    /// <returns>A 32-byte array.</returns>
    public byte[] ToByteArray() => _value.ToByteArray();

    /// <summary>
    /// Formats this <see cref="BlobId"/> as a 64-character lowercase hexadecimal string.
    /// </summary>
    /// <returns>The 64-character hexadecimal string.</returns>
    public string ToHexString() => Convert.ToHexStringLower(_value.AsSpan());

    /// <summary>
    /// Attempts to parse a 64-character hexadecimal string into a <see cref="BlobId"/>.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> hex, out BlobId result)
    {
        if (hex.Length != ByteLength * 2)
        {
            result = default;
            return false;
        }

        Span<byte> bytes = stackalloc byte[ByteLength];
        if (Convert.FromHexString(hex, bytes, out _, out int written) != OperationStatus.Done ||
            written != ByteLength)
        {
            result = default;
            return false;
        }

        result = new BlobId(new Bytes32(bytes));
        return true;
    }

    /// <summary>
    /// Parses a 64-character hexadecimal string into a <see cref="BlobId"/>.
    /// </summary>
    public static BlobId Parse(ReadOnlySpan<char> hex)
        => TryParse(hex, out BlobId result)
            ? result
            : throw new FormatException("Invalid BlobId hexadecimal string.");

    /// <inheritdoc/>
    public bool Equals(BlobId other) => _value.Equals(other._value);

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is BlobId other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _value.GetHashCode();

    /// <inheritdoc/>
    public int CompareTo(BlobId other)
        => _value.AsSpan().SequenceCompareTo(other._value.AsSpan());

    /// <inheritdoc/>
    public override string ToString() => this.ToHexString();

    /// <summary>Implicitly converts a <see cref="BlobId"/> to its underlying <see cref="Bytes32"/>.</summary>
    public static implicit operator Bytes32(BlobId id) => id._value;

    /// <summary>Explicitly converts a <see cref="Bytes32"/> to a <see cref="BlobId"/>.</summary>
    public static explicit operator BlobId(Bytes32 value) => new(value);

    /// <summary>Determines whether two <see cref="BlobId"/> values are equal.</summary>
    public static bool operator ==(BlobId left, BlobId right) => left.Equals(right);

    /// <summary>Determines whether two <see cref="BlobId"/> values are not equal.</summary>
    public static bool operator !=(BlobId left, BlobId right) => !left.Equals(right);

    /// <summary>Determines whether <paramref name="left"/> is less than <paramref name="right"/>.</summary>
    public static bool operator <(BlobId left, BlobId right) => left.CompareTo(right) < 0;

    /// <summary>Determines whether <paramref name="left"/> is less than or equal to <paramref name="right"/>.</summary>
    public static bool operator <=(BlobId left, BlobId right) => left.CompareTo(right) <= 0;

    /// <summary>Determines whether <paramref name="left"/> is greater than <paramref name="right"/>.</summary>
    public static bool operator >(BlobId left, BlobId right) => left.CompareTo(right) > 0;

    /// <summary>Determines whether <paramref name="left"/> is greater than or equal to <paramref name="right"/>.</summary>
    public static bool operator >=(BlobId left, BlobId right) => left.CompareTo(right) >= 0;
}
