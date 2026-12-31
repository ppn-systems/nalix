// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Nalix.Database.Generators.Internal;

internal static class SchemaModelHelpers
{
    public static bool TryGetColumnMember(ISymbol member, out ITypeSymbol? memberType)
    {
        if (member.DeclaredAccessibility != Accessibility.Public || member.IsStatic)
        {
            memberType = null;
            return false;
        }

        if (member is IFieldSymbol field)
        {
            if (field.IsConst || field.IsImplicitlyDeclared)
            {
                memberType = null;
                return false;
            }

            memberType = field.Type;
            return true;
        }

        if (member is IPropertySymbol property)
        {
            if (property.IsIndexer || property.GetMethod is null || property.SetMethod is null)
            {
                memberType = null;
                return false;
            }

            memberType = property.Type;
            return true;
        }

        memberType = null;
        return false;
    }

    public static bool TryMapColumnKind(
        ITypeSymbol type,
        INamedTypeSymbol? guidSymbol,
        INamedTypeSymbol? readOnlyMemoryOpen,
        INamedTypeSymbol? bytes32Symbol,
        INamedTypeSymbol? blobIdSymbol,
        out DatabaseSchemaGenerator.ColumnKind kind,
        out int fixedSize,
        out string typeDisplay,
        out bool isComparable,
        out bool isNullable)
    {
        isNullable = false;
        if (type is INamedTypeSymbol nullableType &&
            nullableType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nullableType.TypeArguments.Length == 1)
        {
            isNullable = true;
            type = nullableType.TypeArguments[0];
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                kind = DatabaseSchemaGenerator.ColumnKind.Boolean;
                fixedSize = 1;
                typeDisplay = isNullable ? "bool?" : "bool";
                isComparable = true;
                return true;
            case SpecialType.System_Byte:
                kind = DatabaseSchemaGenerator.ColumnKind.Byte;
                fixedSize = 1;
                typeDisplay = isNullable ? "byte?" : "byte";
                isComparable = true;
                return true;
            case SpecialType.System_SByte:
                kind = DatabaseSchemaGenerator.ColumnKind.SByte;
                fixedSize = 1;
                typeDisplay = isNullable ? "sbyte?" : "sbyte";
                isComparable = true;
                return true;
            case SpecialType.System_Int16:
                kind = DatabaseSchemaGenerator.ColumnKind.Int16;
                fixedSize = 2;
                typeDisplay = isNullable ? "short?" : "short";
                isComparable = true;
                return true;
            case SpecialType.System_UInt16:
                kind = DatabaseSchemaGenerator.ColumnKind.UInt16;
                fixedSize = 2;
                typeDisplay = isNullable ? "ushort?" : "ushort";
                isComparable = true;
                return true;
            case SpecialType.System_Int32:
                kind = DatabaseSchemaGenerator.ColumnKind.Int32;
                fixedSize = 4;
                typeDisplay = isNullable ? "int?" : "int";
                isComparable = true;
                return true;
            case SpecialType.System_UInt32:
                kind = DatabaseSchemaGenerator.ColumnKind.UInt32;
                fixedSize = 4;
                typeDisplay = isNullable ? "uint?" : "uint";
                isComparable = true;
                return true;
            case SpecialType.System_Int64:
                kind = DatabaseSchemaGenerator.ColumnKind.Int64;
                fixedSize = 8;
                typeDisplay = isNullable ? "long?" : "long";
                isComparable = true;
                return true;
            case SpecialType.System_UInt64:
                kind = DatabaseSchemaGenerator.ColumnKind.UInt64;
                fixedSize = 8;
                typeDisplay = isNullable ? "ulong?" : "ulong";
                isComparable = true;
                return true;
            case SpecialType.System_Single:
                kind = DatabaseSchemaGenerator.ColumnKind.Single;
                fixedSize = 4;
                typeDisplay = isNullable ? "float?" : "float";
                isComparable = true;
                return true;
            case SpecialType.System_Double:
                kind = DatabaseSchemaGenerator.ColumnKind.Double;
                fixedSize = 8;
                typeDisplay = isNullable ? "double?" : "double";
                isComparable = true;
                return true;
            case SpecialType.System_Decimal:
                kind = DatabaseSchemaGenerator.ColumnKind.Decimal;
                fixedSize = 16;
                typeDisplay = isNullable ? "decimal?" : "decimal";
                isComparable = true;
                return true;
            case SpecialType.System_String:
                if (isNullable)
                {
                    break;
                }

                kind = DatabaseSchemaGenerator.ColumnKind.String;
                fixedSize = 4;
                typeDisplay = "string";
                isComparable = true;
                return true;
            case SpecialType.None:
                break;
            case SpecialType.System_Object:
                break;
            case SpecialType.System_Enum:
                break;
            case SpecialType.System_MulticastDelegate:
                break;
            case SpecialType.System_Delegate:
                break;
            case SpecialType.System_ValueType:
                break;
            case SpecialType.System_Void:
                break;
            case SpecialType.System_Char:
                break;
            case SpecialType.System_IntPtr:
                break;
            case SpecialType.System_UIntPtr:
                break;
            case SpecialType.System_Array:
                break;
            case SpecialType.System_Collections_IEnumerable:
                break;
            case SpecialType.System_Collections_Generic_IEnumerable_T:
                break;
            case SpecialType.System_Collections_Generic_IList_T:
                break;
            case SpecialType.System_Collections_Generic_ICollection_T:
                break;
            case SpecialType.System_Collections_IEnumerator:
                break;
            case SpecialType.System_Collections_Generic_IEnumerator_T:
                break;
            case SpecialType.System_Collections_Generic_IReadOnlyList_T:
                break;
            case SpecialType.System_Collections_Generic_IReadOnlyCollection_T:
                break;
            case SpecialType.System_Nullable_T:
                break;
            case SpecialType.System_DateTime:
                break;
            case SpecialType.System_Runtime_CompilerServices_IsVolatile:
                break;
            case SpecialType.System_IDisposable:
                break;
            case SpecialType.System_TypedReference:
                break;
            case SpecialType.System_ArgIterator:
                break;
            case SpecialType.System_RuntimeArgumentHandle:
                break;
            case SpecialType.System_RuntimeFieldHandle:
                break;
            case SpecialType.System_RuntimeMethodHandle:
                break;
            case SpecialType.System_RuntimeTypeHandle:
                break;
            case SpecialType.System_IAsyncResult:
                break;
            case SpecialType.System_AsyncCallback:
                break;
            case SpecialType.System_Runtime_CompilerServices_RuntimeFeature:
                break;
            case SpecialType.System_Runtime_CompilerServices_PreserveBaseOverridesAttribute:
                break;
            case SpecialType.System_Runtime_CompilerServices_InlineArrayAttribute:
                break;
            default:
                break;
        }

        if (!isNullable &&
            type is IArrayTypeSymbol arrayType &&
            arrayType.Rank == 1 &&
            arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            kind = DatabaseSchemaGenerator.ColumnKind.Binary;
            fixedSize = 4;
            typeDisplay = "byte[]";
            isComparable = false;
            return true;
        }

        if (!isNullable &&
            readOnlyMemoryOpen is not null &&
            type is INamedTypeSymbol romType &&
            romType.IsGenericType &&
            romType.TypeArguments.Length == 1 &&
            romType.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            SymbolEqualityComparer.Default.Equals(romType.OriginalDefinition, readOnlyMemoryOpen))
        {
            kind = DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary;
            fixedSize = 4;
            typeDisplay = "global::System.ReadOnlyMemory<byte>";
            isComparable = false;
            return true;
        }

        if (guidSymbol is not null && SymbolEqualityComparer.Default.Equals(type, guidSymbol))
        {
            kind = DatabaseSchemaGenerator.ColumnKind.Guid;
            fixedSize = 16;
            typeDisplay = isNullable ? "global::System.Guid?" : "global::System.Guid";
            isComparable = true;
            return true;
        }

        if (blobIdSymbol is not null && SymbolEqualityComparer.Default.Equals(type, blobIdSymbol))
        {
            kind = DatabaseSchemaGenerator.ColumnKind.BlobId;
            fixedSize = 32;
            typeDisplay = isNullable
                ? "global::Nalix.Database.Abstractions.Primitives.BlobId?"
                : "global::Nalix.Database.Abstractions.Primitives.BlobId";
            isComparable = true;
            return true;
        }

        if (bytes32Symbol is not null && SymbolEqualityComparer.Default.Equals(type, bytes32Symbol))
        {
            kind = DatabaseSchemaGenerator.ColumnKind.Bytes32;
            fixedSize = 32;
            typeDisplay = isNullable
                ? "global::Nalix.Abstractions.Primitives.Bytes32?"
                : "global::Nalix.Abstractions.Primitives.Bytes32";
            isComparable = false;
            return true;
        }

        kind = default;
        fixedSize = 0;
        typeDisplay = string.Empty;
        isComparable = false;
        return false;
    }

    public static string ExtractDefaultLiteral(
        ISymbol member,
        INamedTypeSymbol colDefaultAttr,
        DatabaseSchemaGenerator.ColumnKind kind)
    {
        ImmutableArray<AttributeData> attrs = member.GetAttributes();
        for (int i = 0; i < attrs.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(attrs[i].AttributeClass, colDefaultAttr))
            {
                continue;
            }

            if (attrs[i].ConstructorArguments.Length == 0)
            {
                return string.Empty;
            }

            object? val = attrs[i].ConstructorArguments[0].Value;
            return FormatDefaultLiteral(val, kind);
        }

        return string.Empty;
    }

    private static string FormatDefaultLiteral(object? val, DatabaseSchemaGenerator.ColumnKind kind)
    {
        if (val is null)
        {
            return string.Empty;
        }

        switch (kind)
        {
            case DatabaseSchemaGenerator.ColumnKind.Boolean:
                return val is bool b ? (b ? "true" : "false") : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.Byte:
                return TryConvertSignedIntegral(val, out long u8) && u8 >= byte.MinValue && u8 <= byte.MaxValue
                    ? $"(byte){u8.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.SByte:
                return TryConvertSignedIntegral(val, out long i8) && i8 >= sbyte.MinValue && i8 <= sbyte.MaxValue
                    ? $"(sbyte){i8.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.Int16:
                return TryConvertSignedIntegral(val, out long i16) && i16 >= short.MinValue && i16 <= short.MaxValue
                    ? $"(short){i16.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.UInt16:
                return TryConvertSignedIntegral(val, out long u16) && u16 >= ushort.MinValue && u16 <= ushort.MaxValue
                    ? $"(ushort){u16.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.Int32:
                return TryConvertSignedIntegral(val, out long i32) && i32 >= int.MinValue && i32 <= int.MaxValue
                    ? ((int)i32).ToString(CultureInfo.InvariantCulture)
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.UInt32:
                return TryConvertSignedIntegral(val, out long u32) && u32 >= uint.MinValue && u32 <= uint.MaxValue
                    ? $"{((uint)u32).ToString(CultureInfo.InvariantCulture)}U"
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.Int64:
                return TryConvertSignedIntegral(val, out long i64)
                    ? $"{i64.ToString(CultureInfo.InvariantCulture)}L"
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.UInt64:
                if (val is ulong u64)
                {
                    return $"{u64.ToString(CultureInfo.InvariantCulture)}UL";
                }

                return TryConvertSignedIntegral(val, out long nonNeg) && nonNeg >= 0
                    ? $"{((ulong)nonNeg).ToString(CultureInfo.InvariantCulture)}UL"
                    : string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.Single:
                if (TryConvertDouble(val, out double fVal))
                {
                    float f32 = (float)fVal;
                    if (float.IsNaN(f32))
                    {
                        return "float.NaN";
                    }

                    if (float.IsPositiveInfinity(f32))
                    {
                        return "float.PositiveInfinity";
                    }

                    if (float.IsNegativeInfinity(f32))
                    {
                        return "float.NegativeInfinity";
                    }

                    return $"{f32.ToString("R", CultureInfo.InvariantCulture)}F";
                }

                return string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.Double:
                if (TryConvertDouble(val, out double f64))
                {
                    if (double.IsNaN(f64))
                    {
                        return "double.NaN";
                    }

                    if (double.IsPositiveInfinity(f64))
                    {
                        return "double.PositiveInfinity";
                    }

                    if (double.IsNegativeInfinity(f64))
                    {
                        return "double.NegativeInfinity";
                    }

                    return $"{f64.ToString("R", CultureInfo.InvariantCulture)}D";
                }

                return string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.Decimal:
                if (val is decimal dec)
                {
                    return $"{dec.ToString(CultureInfo.InvariantCulture)}M";
                }

                if (val is ulong u64Dec)
                {
                    return $"{((decimal)u64Dec).ToString(CultureInfo.InvariantCulture)}M";
                }

                if (TryConvertSignedIntegral(val, out long i64Dec))
                {
                    return $"{((decimal)i64Dec).ToString(CultureInfo.InvariantCulture)}M";
                }

                return string.Empty;

            case DatabaseSchemaGenerator.ColumnKind.String:
                return val is string s ? SymbolDisplay.FormatLiteral(s, quote: true) : string.Empty;

            default:
                return string.Empty;
        }
    }

    private static bool TryConvertSignedIntegral(object val, out long result)
    {
        switch (val)
        {
            case byte u8:
                result = u8;
                return true;
            case sbyte i8:
                result = i8;
                return true;
            case short i16:
                result = i16;
                return true;
            case ushort u16:
                result = u16;
                return true;
            case int i32:
                result = i32;
                return true;
            case uint u32:
                result = u32;
                return true;
            case long i64:
                result = i64;
                return true;
            case ulong u64 when u64 <= long.MaxValue:
                result = (long)u64;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryConvertDouble(object val, out double result)
    {
        switch (val)
        {
            case float f32:
                result = f32;
                return true;
            case double f64:
                result = f64;
                return true;
            case ulong u64:
                result = u64;
                return true;
            default:
                if (TryConvertSignedIntegral(val, out long i64))
                {
                    result = i64;
                    return true;
                }

                result = 0;
                return false;
        }
    }

    public static string EscapeIdentifier(string id)
        => SyntaxFacts.GetKeywordKind(id) != SyntaxKind.None ||
           SyntaxFacts.GetContextualKeywordKind(id) != SyntaxKind.None
            ? "@" + id
            : id;

    public static string EscapeNamespace(string ns)
    {
        if (string.IsNullOrEmpty(ns))
        {
            return string.Empty;
        }

        string[] parts = ns.Split('.');
        StringBuilder sb = new(ns.Length + parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                _ = sb.Append('.');
            }

            _ = sb.Append(EscapeIdentifier(parts[i]));
        }

        return sb.ToString();
    }

    public static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        ImmutableArray<AttributeData> attributes = symbol.GetAttributes();
        for (int i = 0; i < attributes.Length; i++)
        {
            if (SymbolEqualityComparer.Default.Equals(attributes[i].AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    public static uint Fnv1a32(string text)
    {
        uint hash = 2166136261U;
        for (int i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 16777619U;
        }

        return hash;
    }

    /// <summary>
    /// Builds a generated-file hint name prefix for a type. Roslyn compares hint names case-insensitively, so the prefix ends with
    /// a hash of the exact (case-sensitive) name to keep types whose names differ only in case apart.
    /// </summary>
    public static string CreateHintPrefix(string namespaceName, string typeName)
    {
        string name = (string.IsNullOrEmpty(namespaceName) ? typeName : $"{namespaceName}.{typeName}").Replace("@", string.Empty);
        return $"{name}.{Fnv1a32(name).ToString("X8", CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Escapes <paramref name="value"/> for use between the quotes of a regular C# string literal
    /// (backslashes, quotes, newlines and other control characters).
    /// </summary>
    public static string Escape(string value)
    {
        string literal = SymbolDisplay.FormatLiteral(value, quote: true);
        return literal.Substring(1, literal.Length - 2);
    }
}
