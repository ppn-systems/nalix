// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The layout of a COLUMN record (see <see cref="HistoryFormat"/>), as a view on its bytes.
/// </summary>
internal readonly ref struct ColumnRecord
{
    public const int HeaderSize = 1 + sizeof(ushort) + 1;

    private readonly ReadOnlySpan<byte> _record;

    public ColumnRecord(ReadOnlySpan<byte> record) => _record = record;

    public ushort Id => BinaryPrimitives.ReadUInt16LittleEndian(_record[1..]);

    public string Name => Encoding.UTF8.GetString(_record[HeaderSize..]);

    /// <summary>The length of the whole record that starts with <paramref name="header"/>.</summary>
    public static int LengthOf(ReadOnlySpan<byte> header) => HeaderSize + header[3];

    /// <summary>Encodes a record into <paramref name="destination"/> and returns its length.</summary>
    public static int Write(Span<byte> destination, ushort id, ReadOnlySpan<char> name)
    {
        int byteCount = Encoding.UTF8.GetBytes(name, destination[HeaderSize..]);
        destination[0] = HistoryFormat.ColumnTag;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[1..], id);
        destination[3] = (byte)byteCount;
        return HeaderSize + byteCount;
    }
}
