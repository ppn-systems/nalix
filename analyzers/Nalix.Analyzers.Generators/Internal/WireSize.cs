// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Generators.Internal;

/// <summary>
/// A wire size that does not depend on the value, as generated code states it: a number of bytes, plus one
/// <c>Unsafe.SizeOf&lt;T&gt;()</c> for every struct written raw, whose size only the runtime knows, or a measurement where
/// the generated code cannot name the parts of a value.
/// </summary>
internal readonly struct WireSize
{
    private readonly int _bytes;
    private readonly string? _raw;

    public WireSize(int bytes) : this(bytes, null)
    {
    }

    private WireSize(int bytes, string? raw)
    {
        _bytes = bytes;
        _raw = raw;
    }

    public static WireSize SizeOf(string typeName)
        => new(0, $" + global::System.Runtime.CompilerServices.Unsafe.SizeOf<{typeName}>()");

    // The method the generator adds to a packet that measures an unmanaged value.
    public const string MeasureMethodName = "MeasureWireSize";

    // The bytes a formatter writes for the value of an expression, counted by writing them: it allocates.
    // LiteSerializer copies an unmanaged value as it lies in memory, which is not what a packet writes for a
    // [GenerateFormatter] struct, so that one goes to its formatter.
    public static WireSize Measured(string value, ITypeSymbol type)
        => new(0, type.IsUnmanagedType
            ? $" + {MeasureMethodName}({value})"
            : $" + global::{KnownNames.LiteSerializerNamespace}.{KnownNames.LiteSerializerName}.Serialize({value}).Length");

    public static WireSize operator +(WireSize left, WireSize right) => new(left._bytes + right._bytes, left._raw + right._raw);

    /// <summary>
    /// Gets the expression as a factor of a product: in parentheses when it is a sum.
    /// </summary>
    public string AsFactor()
    {
        string expression = this.ToString();
        return expression.Contains(" + ") ? $"({expression})" : expression;
    }

    public override string ToString()
    {
        if (string.IsNullOrEmpty(_raw))
        {
            return _bytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // Every term of _raw starts with " + ".
        return _bytes == 0 ? _raw!.Substring(3) : _bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + _raw;
    }
}
