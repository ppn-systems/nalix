// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Tests.TestSupport;

[Table("all_types")]
public partial struct AllTypesRow
{
    [Key]
    public ulong Id;

    public bool BoolVal;
    public bool? NullableBoolVal;
    public byte ByteVal;
    public byte? NullableByteVal;
    public sbyte SByteVal;
    public sbyte? NullableSByteVal;
    public short Int16Val;
    public short? NullableInt16Val;
    public ushort UInt16Val;
    public ushort? NullableUInt16Val;
    public int Int32Val;
    public int? NullableInt32Val;
    public uint UInt32Val;
    public uint? NullableUInt32Val;
    public long Int64Val;
    public long? NullableInt64Val;
    public ulong? NullableUInt64Val;
    public float SingleVal;
    public float? NullableSingleVal;
    public double DoubleVal;
    public double? NullableDoubleVal;
    public decimal DecimalVal;
    public decimal? NullableDecimalVal;
    public Guid GuidVal;
    public Guid? NullableGuidVal;
    public string StringVal;
    public byte[] BinaryVal;
    public ReadOnlyMemory<byte> ReadOnlyBinaryVal;
    public BlobId BlobVal;
    public BlobId? NullableBlobVal;
    public Bytes32 Bytes32Val;
    public Bytes32? NullableBytes32Val;
}
