// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>
/// Builds a day file byte by byte in the format older versions wrote (column and 0x02 sample records only),
/// without going through the code under test.
/// </summary>
internal sealed class OldHistoryFile
{
    private readonly List<byte> _bytes = [.. "NXH1"u8];

    public OldHistoryFile Column(ushort id, string name)
    {
        Span<byte> head = stackalloc byte[4];
        head[0] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(head[1..], id);
        head[3] = (byte)Encoding.UTF8.GetByteCount(name);
        _bytes.AddRange(head);
        _bytes.AddRange(Encoding.UTF8.GetBytes(name));
        return this;
    }

    public OldHistoryFile Sample(long time, params (ushort Id, float Value)[] pairs)
    {
        Span<byte> head = stackalloc byte[11];
        head[0] = 0x02;
        BinaryPrimitives.WriteInt64LittleEndian(head[1..], time);
        BinaryPrimitives.WriteUInt16LittleEndian(head[9..], (ushort)pairs.Length);
        _bytes.AddRange(head);

        Span<byte> pair = stackalloc byte[6];
        foreach ((ushort id, float value) in pairs)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(pair, id);
            BinaryPrimitives.WriteSingleLittleEndian(pair[2..], value);
            _bytes.AddRange(pair);
        }

        return this;
    }

    public void Save(string path)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [.. _bytes]);
    }
}
