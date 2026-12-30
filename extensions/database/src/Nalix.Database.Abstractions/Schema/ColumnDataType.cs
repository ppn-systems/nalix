// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Enumerates the supported column primitive types for <c>Nalix.Database</c> table schemas.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1720:Identifier contains type name",
    Justification = "Enum intentionally mirrors .NET primitive type names for column schemas.")]
public enum ColumnDataType : byte
{
    /// <summary>8-bit boolean value.</summary>
    Boolean = 1,

    /// <summary>Unsigned 8-bit integer.</summary>
    Byte = 2,

    /// <summary>Signed 8-bit integer.</summary>
    SByte = 3,

    /// <summary>Signed 16-bit integer.</summary>
    Int16 = 4,

    /// <summary>Unsigned 16-bit integer.</summary>
    UInt16 = 5,

    /// <summary>Signed 32-bit integer.</summary>
    Int32 = 6,

    /// <summary>Unsigned 32-bit integer.</summary>
    UInt32 = 7,

    /// <summary>Signed 64-bit integer.</summary>
    Int64 = 8,

    /// <summary>Unsigned 64-bit integer.</summary>
    UInt64 = 9,

    /// <summary>32-bit IEEE 754 floating-point number.</summary>
    Single = 10,

    /// <summary>64-bit IEEE 754 floating-point number.</summary>
    Double = 11,

    /// <summary>128-bit decimal number.</summary>
    Decimal = 12,

    /// <summary>128-bit globally unique identifier.</summary>
    Guid = 13,

    /// <summary>Variable-length UTF-8 string stored in the blob arena.</summary>
    String = 14,

    /// <summary>Variable-length binary byte array stored in the blob arena.</summary>
    Binary = 15,

    /// <summary>256-bit content-addressed file store identifier (<see cref="Primitives.BlobId"/>).</summary>
    BlobId = 16,

    /// <summary>256-bit fixed buffer (<see cref="Nalix.Abstractions.Primitives.Bytes32"/>).</summary>
    Bytes32 = 17
}
