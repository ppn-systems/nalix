// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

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
            return val switch
            {
                bool b => b ? "true" : "false",
                byte u8 when kind == DatabaseSchemaGenerator.ColumnKind.Byte => $"(byte){u8}",
                sbyte i8 when kind == DatabaseSchemaGenerator.ColumnKind.SByte => $"(sbyte){i8}",
                short i16 when kind == DatabaseSchemaGenerator.ColumnKind.Int16 => $"(short){i16}",
                ushort u16 when kind == DatabaseSchemaGenerator.ColumnKind.UInt16 => $"(ushort){u16}",
                int i32 => i32.ToString(CultureInfo.InvariantCulture),
                uint u32 => $"{u32.ToString(CultureInfo.InvariantCulture)}U",
                long i64 => $"{i64.ToString(CultureInfo.InvariantCulture)}L",
                ulong u64 => $"{u64.ToString(CultureInfo.InvariantCulture)}UL",
                float f32 => $"{f32.ToString("R", CultureInfo.InvariantCulture)}F",
                double f64 => $"{f64.ToString("R", CultureInfo.InvariantCulture)}D",
                string s => $"\"{Escape(s)}\"",
                _ => string.Empty
            };
        }

        return string.Empty;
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

    public static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
