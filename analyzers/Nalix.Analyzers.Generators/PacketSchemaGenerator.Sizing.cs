// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

public sealed partial class PacketSchemaGenerator
{
    // layout is true while sizing the fields of a struct written raw: there a field takes its in-memory size.
    private static int GET_FIXED_SIZE(ITypeSymbol type, bool layout = false)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return GET_FIXED_SIZE(((INamedTypeSymbol)type).EnumUnderlyingType!);
        }

#pragma warning disable IDE0010 // Add missing cases
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_Byte:
            case SpecialType.System_SByte: return 1;

            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Char: return 2;

            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Single: return 4;

            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Double:
            case SpecialType.System_DateTime: return 8;

            case SpecialType.System_Decimal: return 16;
        }
#pragma warning restore IDE0010 // Add missing cases

        // ---- All generic / named types ----
        if (type is not INamedTypeSymbol named)
        {
            return 0;
        }

        // Nullable<T>  →  NOT fixed (1-byte tag + optional payload)
        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return 0;
        }

        // ValueTuple arities 2-5  →  never a compile-time constant. An all-unmanaged tuple member is
        // written raw, so its size is the runtime's auto-layout size (padding included), which
        // BUILD_SIZE_EXPRESSION emits as Unsafe.SizeOf; any other tuple, and any tuple inside T?,
        // a collection or another tuple, is sized item by item.
        if (IS_VALUE_TUPLE(named))
        {
            return 0;
        }

        // [FixedSize(N)] attribute
        int attrSize = GET_FIXED_SIZE_FROM_ATTRIBUTE(named);
        if (attrSize > 0)
        {
            return attrSize;
        }

        // A [GenerateFormatter] struct is written member by member, so on the wire it has no padding and
        // no [SerializeIgnore] members: its size is the sum of its serialized members, not its layout.
        if (!layout && named.TypeKind == TypeKind.Struct && HAS_GENERATE_FORMATTER(named))
        {
            return GET_SERIALIZED_MEMBERS_FIXED_SIZE(named);
        }

        // Hard-coded legacy names  (kept for backwards-compat)
        if (named.Name == "Bytes32")
        {
            return 32;
        }

        if (named.Name == "Bytes64")
        {
            return 64;
        }

        // Well-known BCL structs that happen to be unmanaged
        switch (named.Name)
        {
            case KnownNames.GuidName: return 16;
            case KnownNames.TimeSpanName: return 8;
            case KnownNames.TimeOnlyName: return 8;
            case KnownNames.DateOnlyName: return 4;
            case KnownNames.DateTimeOffsetName: return 16;
            default:
                break;
        }

        // BCL numeric structs whose real fields are hidden in reference assemblies,
        // so the field walk below would size them from a placeholder field.
        if (named.ContainingNamespace?.ToDisplayString() == "System")
        {
            switch (named.Name)
            {
                case "Half": return 2;
                case "Int128":
                case "UInt128": return 16;
                default:
                    break;
            }
        }

        // nint/nuint are pointer-sized, and framework reference assemblies replace private struct
        // fields with placeholders (_dummy, _dummyPrimitive), so a field walk would mis-size them
        // (Range, Complex, KeyValuePair<,>, ...). BUILD_SIZE_EXPRESSION sizes these at runtime.
        if (named.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr || HAS_PLACEHOLDER_FIELDS(named))
        {
            return 0;
        }

        // Generic unmanaged struct: walk fields and sum up
        // (covers user-defined structs that carry only blittable fields)
        if (named.TypeKind == TypeKind.Struct && IS_UNMANAGED_STRUCT(named))
        {
            return COMPUTE_STRUCT_FIELD_SUM(named);
        }

        // Everything else (string, arrays, collections, …) is dynamic
        return 0;
    }

    private static bool HAS_PLACEHOLDER_FIELDS(INamedTypeSymbol type)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, Name: "_dummy" or "_dummyPrimitive" })
            {
                return true;
            }
        }
        return false;
    }

    // Mirrors SerializeFormatterGenerator.CanUseDirectUnmanagedSerialization for types without a
    // compile-time size: the formatter writes these with WriteUnmanaged, i.e. Unsafe.SizeOf<T>() bytes.
    private static bool IS_RAW_UNMANAGED_STRUCT(ITypeSymbol type)
        => type.TypeKind == TypeKind.Struct
        && type.IsUnmanagedType
        && type is INamedTypeSymbol { OriginalDefinition.SpecialType: not SpecialType.System_Nullable_T }
        && !type.GetAttributes().Any(a => a.AttributeClass?.Name == KnownNames.GenerateFormatterAttributeName);

    private static bool IS_BUFFER_LEASE(ITypeSymbol type) =>
        type.Name == "BufferLease" && type.ContainingNamespace?.ToDisplayString() == KnownNames.CodecMemoryNamespace;

    // isMember is true only where the generated formatter writes the value itself. Anywhere else
    // (inside T?, a collection, a dictionary or another tuple) a tuple goes through ValueTupleFormatter,
    // which writes item by item with no padding.
    private static string BUILD_SIZE_EXPRESSION(ITypeSymbol type, string accessor, bool isMember = true, HashSet<ITypeSymbol>? expanding = null)
    {
        // ---- Fixed-size shortcut ----
        int fixedSize = GET_FIXED_SIZE(type);
        if (fixedSize > 0)
        {
            return fixedSize.ToString();
        }

        // ---- string ----
        if (type.SpecialType == SpecialType.System_String)
        {
            return $"({accessor} is null ? 4 : 4 + global::System.Text.Encoding.UTF8.GetByteCount({accessor}))";
        }

        // ---- BufferLease (length prefix + pooled bytes) ----
        if (IS_BUFFER_LEASE(type))
        {
            return $"({accessor} is null ? 4 : 4 + {accessor}.Length)";
        }

        // ---- Nullable<T> ----
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableNamed)
        {
            ITypeSymbol inner = nullableNamed.TypeArguments[0];
            int innerFixed = GET_FIXED_SIZE(inner);
            string innerExpr = innerFixed > 0
                ? $"(1 + {innerFixed})"
                : $"(1 + {BUILD_SIZE_EXPRESSION(inner, $"{accessor}.Value", isMember: false, expanding)})";

            return $"({accessor}.HasValue ? {innerExpr} : 1)";
        }

        // ---- Arrays ----
        if (type is IArrayTypeSymbol arrayType)
        {
            return BUILD_ARRAY_SIZE_EXPRESSION(arrayType, accessor, expanding);
        }

        if (type is INamedTypeSymbol named)
        {
            // ---- ValueTuple ----
            if (IS_VALUE_TUPLE(named))
            {
                // The formatter writes an all-unmanaged tuple member with WriteUnmanaged.
                return named.IsUnmanagedType && isMember
                    ? $"global::System.Runtime.CompilerServices.Unsafe.SizeOf<{named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()"
                    : BUILD_VALUE_TUPLE_SIZE_EXPRESSION(named, accessor, expanding);
            }

            if (named.IsGenericType)
            {
                ITypeSymbol[] args = [.. named.TypeArguments];
                string def = named.OriginalDefinition.ToDisplayString();

                // List<T> / HashSet<T> / Queue<T> / Stack<T> / IReadOnlyList<T>
                if (def is "System.Collections.Generic.List<T>" or "System.Collections.Generic.HashSet<T>" or "System.Collections.Generic.Queue<T>" or "System.Collections.Generic.Stack<T>" or "System.Collections.Generic.IReadOnlyList<T>")
                {
                    return BUILD_SEQUENCE_SIZE_EXPRESSION(args[0], accessor, countProperty: "Count", expanding);
                }

                // ImmutableArray<T>
                if (def == "System.Collections.Immutable.ImmutableArray<T>")
                {
                    return BUILD_IMMUTABLE_ARRAY_SIZE_EXPRESSION(args[0], accessor, expanding);
                }

                // Dictionary<TKey, TValue>
                if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                {
                    return BUILD_DICTIONARY_SIZE_EXPRESSION(args[0], args[1], accessor, expanding);
                }

                // Memory<T> / ReadOnlyMemory<T>  (T must be unmanaged)
                if (def is "System.Memory<T>" or "System.ReadOnlyMemory<T>")
                {
                    ITypeSymbol elemType = args[0];
                    int elemFixed = GET_FIXED_SIZE(elemType);
                    if (elemFixed > 0)
                    {
                        return $"(4 + ({accessor}.Length * {elemFixed}))";
                    }

                    // Unsupported element type — emit 4 (length-prefix only)
                    return "4";
                }
            }

            // ---- IPacket (concrete or polymorphic) ----
            if (IMPLEMENTSI_PACKET(named))
            {
                return $"({accessor} is null ? 0 : {accessor}.Length)";
            }

            // ---- Unmanaged struct written raw (padding included) ----
            if (isMember && IS_RAW_UNMANAGED_STRUCT(named))
            {
                return $"global::System.Runtime.CompilerServices.Unsafe.SizeOf<{named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()";
            }
        }

        // ---- Custom Classes / Structs (Fallback) ----
        if (type.TypeKind is TypeKind.Class or TypeKind.Struct)
        {
            // Size the same members, in the same way, that the generated formatter serializes
            // (base-class members, internal/[SerializeOrder] members, [SerializeIgnore] honoured).
            List<ISymbol> members = SerializationMember.Resolve(type);

            if (members.Count == 0)
            {
                return "0";
            }

            if (type.IsTupleType)
            {
                INamedTypeSymbol tuple = (INamedTypeSymbol)type;

                // ValueTuples have both named elements and Item1, Item2 aliases. 
                // We use the underlying elements to ensure we only count each logical field once.
                List<string> tupleParts = new();
                for (int i = 0; i < tuple.TupleElements.Length; i++)
                {
                    IFieldSymbol e = tuple.TupleElements[i];

                    // Use Item1, Item2... as the accessor to avoid confusion between names and aliases
                    tupleParts.Add(BUILD_SIZE_EXPRESSION(e.Type, $"{accessor}.Item{i + 1}", expanding: expanding));
                }
                return $"({string.Join(" + ", tupleParts)})";
            }

            expanding ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (!expanding.Add(type))
            {
                // The type holds itself (a tree node with a List of its own type): inlining its members again would
                // never end, so measure this value at run time with the formatter that writes it.
                string measured = $"global::{KnownNames.LiteSerializerNamespace}.{KnownNames.LiteSerializerName}.Serialize({accessor}).Length";
                return type.IsReferenceType ? $"({accessor} is null ? 0 : {measured})" : measured;
            }

            List<string> parts = new();
            foreach (ISymbol member in members)
            {
                parts.Add(BUILD_SIZE_EXPRESSION(GET_MEMBER_TYPE(member), $"{accessor}.{SerializationMember.AccessName(member)}", expanding: expanding));
            }

            _ = expanding.Remove(type);

            string sum = string.Join(" + ", parts);
            if (type.IsReferenceType)
            {
                return $"({accessor} is null ? 0 : {sum})";
            }

            return $"({sum})";
        }

        return "0";
    }

    // visiting holds the [GenerateFormatter] types being summed, so a type that contains itself adds nothing more.
    private static int GET_MIN_SIZE(ITypeSymbol type, HashSet<ITypeSymbol>? visiting = null)
    {
        int fixedSize = GET_FIXED_SIZE(type);
        if (fixedSize > 0)
        {
            return fixedSize;
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
        {
            return 1;
        }

        if (type is INamedTypeSymbol named && IMPLEMENTSI_PACKET(named))
        {
            return 0;
        }

        // Any struct is at least one byte; StaticSize must never exceed the real wire size.
        if (IS_RAW_UNMANAGED_STRUCT(type) && !type.IsTupleType)
        {
            return 1;
        }

        if (type.IsTupleType && type is INamedTypeSymbol tuple)
        {
            int size = 0;
            for (int i = 0; i < tuple.TupleElements.Length; i++)
            {
                size += GET_MIN_SIZE(tuple.TupleElements[i].Type, visiting);
            }

            return size;
        }

        // A nested [GenerateFormatter] class or struct is written member by member with no length prefix of its
        // own, so it can take fewer than four bytes (a single byte member is one byte on the wire).
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } formatted && HAS_GENERATE_FORMATTER(formatted))
        {
            visiting ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (!visiting.Add(formatted))
            {
                return 0;
            }

            int size = 0;
            foreach (ISymbol member in SerializationMember.Resolve(formatted))
            {
                size += GET_MIN_SIZE(GET_MEMBER_TYPE(member), visiting);
            }

            _ = visiting.Remove(formatted);
            return size;
        }

        return 4;
    }

    private static string BUILD_ARRAY_SIZE_EXPRESSION(IArrayTypeSymbol arrayType, string accessor, HashSet<ITypeSymbol>? expanding = null)
    {
        ITypeSymbol elem = arrayType.ElementType;
        string nullCheck = $"{accessor} is null";

        // string[]
        if (elem.SpecialType == SpecialType.System_String)
        {
            // emit: accessor is null ? 4 : 4 + Σ GetStringWireSize(element)
            // We inline it as a helper call to keep the generated code readable.
            return BUILD_STRING_ARRAY_SIZE_EXPRESSION(accessor);
        }

        // Nullable<T>[]  e.g. int?[]
        if (elem is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableElem)
        {
            ITypeSymbol inner = nullableElem.TypeArguments[0];
            int innerFixed = GET_FIXED_SIZE(inner);
            string perItemExpr = innerFixed > 0
                ? $"(item.HasValue ? 1 + {innerFixed} : 1)"
                : $"(item.HasValue ? 1 + {BUILD_SIZE_EXPRESSION(inner, "item.Value", isMember: false, expanding)} : 1)";

            return $"({nullCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var item in {accessor}) _s += {perItemExpr}; return _s; }}))())";
        }

        // Enum[] or unmanaged[]  →  fixed per element
        int elemFixed = GET_FIXED_SIZE(elem);
        if (elemFixed > 0)
        {
            return $"({nullCheck} ? 4 : 4 + ({accessor}.Length * {elemFixed}))";
        }

        // Enum[] with unknown underlying (shouldn't happen, but guard)
        if (elem.TypeKind == TypeKind.Enum)
        {
            int underlyingSize = GET_FIXED_SIZE(((INamedTypeSymbol)elem).EnumUnderlyingType!);
            if (underlyingSize > 0)
            {
                return $"({nullCheck} ? 4 : 4 + ({accessor}.Length * {underlyingSize}))";
            }
        }

        // Reference element arrays (e.g. object[]) — per-element dynamic
        return $"({nullCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var item in {accessor}) _s += {BUILD_SIZE_EXPRESSION(elem, "item", isMember: false, expanding)}; return _s; }}))())";
    }

    // Inline loop for string[]:
    //   accessor is null ? 4
    //       : (() => { int _s = 4; foreach (var s in accessor) _s += s is null ? 4 : 4 + UTF8.GetByteCount(s); return _s; })()
    private static string BUILD_STRING_ARRAY_SIZE_EXPRESSION(string accessor) =>
        $"({accessor} is null ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var _str in {accessor}) _s += _str is null ? 4 : 4 + global::System.Text.Encoding.UTF8.GetByteCount(_str); return _s; }}))())";

    // -------------------------------------------------------------------------
    // Sequence (List / HashSet / Queue / Stack) size helper
    // -------------------------------------------------------------------------

    private static string BUILD_SEQUENCE_SIZE_EXPRESSION(ITypeSymbol elemType, string accessor, string countProperty, HashSet<ITypeSymbol>? expanding = null)
    {
        string nullCheck = $"{accessor} is null";
        int elemFixed = GET_FIXED_SIZE(elemType);

        // Fast path: fixed-size elements
        if (elemFixed > 0)
        {
            return $"({nullCheck} ? 4 : 4 + ({accessor}.{countProperty} * {elemFixed}))";
        }

        // string elements
        if (elemType.SpecialType == SpecialType.System_String)
        {
            return BUILD_STRING_ARRAY_SIZE_EXPRESSION(accessor);
        }

        // Nullable<T> elements
        if (elemType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableElem)
        {
            ITypeSymbol inner = nullableElem.TypeArguments[0];
            int innerFixed = GET_FIXED_SIZE(inner);
            string perItemExpr = innerFixed > 0
                ? $"(item.HasValue ? 1 + {innerFixed} : 1)"
                : $"(item.HasValue ? 1 + {BUILD_SIZE_EXPRESSION(inner, "item.Value", isMember: false, expanding)} : 1)";

            return $"({nullCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var item in {accessor}) _s += {perItemExpr}; return _s; }}))())";
        }

        // Dynamic elements — recursive
        return $"({nullCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var item in {accessor}) _s += {BUILD_SIZE_EXPRESSION(elemType, "item", isMember: false, expanding)}; return _s; }}))())";
    }

    private static string BUILD_IMMUTABLE_ARRAY_SIZE_EXPRESSION(ITypeSymbol elemType, string accessor, HashSet<ITypeSymbol>? expanding = null)
    {
        string defaultCheck = $"{accessor}.IsDefault";
        int elemFixed = GET_FIXED_SIZE(elemType);

        if (elemFixed > 0)
        {
            return $"({defaultCheck} ? 4 : 4 + ({accessor}.Length * {elemFixed}))";
        }

        if (elemType.SpecialType == SpecialType.System_String)
        {
            return $"({defaultCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var _str in {accessor}) _s += _str is null ? 4 : 4 + global::System.Text.Encoding.UTF8.GetByteCount(_str); return _s; }}))())";
        }

        if (elemType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableElem)
        {
            ITypeSymbol inner = nullableElem.TypeArguments[0];
            int innerFixed = GET_FIXED_SIZE(inner);
            string perItemExpr = innerFixed > 0
                ? $"(item.HasValue ? 1 + {innerFixed} : 1)"
                : $"(item.HasValue ? 1 + {BUILD_SIZE_EXPRESSION(inner, "item.Value", isMember: false, expanding)} : 1)";

            return $"({defaultCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var item in {accessor}) _s += {perItemExpr}; return _s; }}))())";
        }

        return $"({defaultCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var item in {accessor}) _s += {BUILD_SIZE_EXPRESSION(elemType, "item", isMember: false, expanding)}; return _s; }}))())";
    }

    private static string BUILD_DICTIONARY_SIZE_EXPRESSION(ITypeSymbol keyType, ITypeSymbol valueType, string accessor, HashSet<ITypeSymbol>? expanding = null)
    {
        string nullCheck = $"{accessor} is null";
        int keyFixed = GET_FIXED_SIZE(keyType);
        int valFixed = GET_FIXED_SIZE(valueType);

        if (keyFixed > 0 && valFixed > 0)
        {
            return $"({nullCheck} ? 4 : 4 + ({accessor}.Count * ({keyFixed} + {valFixed})))";
        }

        // Mixed or both dynamic — foreach loop
        string keyExpr = keyFixed > 0 ? keyFixed.ToString() : BUILD_SIZE_EXPRESSION(keyType, "kvp.Key", isMember: false, expanding);
        string valExpr = valFixed > 0 ? valFixed.ToString() : BUILD_SIZE_EXPRESSION(valueType, "kvp.Value", isMember: false, expanding);

        return $"({nullCheck} ? 4 : ((global::System.Func<int>)(() => {{ int _s = 4; foreach (var kvp in {accessor}) {{ _s += {keyExpr}; _s += {valExpr}; }} return _s; }}))())";
    }

    // Roslyn displays tuple types as "(T1, T2)", so match on IsTupleType rather than the display string.
    private static bool IS_VALUE_TUPLE(INamedTypeSymbol type)
        => type.IsTupleType && type.TypeArguments.Length is >= 2 and <= 5;

    private static string BUILD_VALUE_TUPLE_SIZE_EXPRESSION(INamedTypeSymbol type, string accessor, HashSet<ITypeSymbol>? expanding = null)
    {
        // Arity 2-5: concatenate Item1..Item5
        string[] items = new string[type.TypeArguments.Length];
        for (int i = 0; i < type.TypeArguments.Length; i++)
        {
            ITypeSymbol arg = type.TypeArguments[i];
            string itemAccessor = $"{accessor}.Item{i + 1}";
            int s = GET_FIXED_SIZE(arg);
            items[i] = s > 0 ? s.ToString() : BUILD_SIZE_EXPRESSION(arg, itemAccessor, isMember: false, expanding);
        }
        return $"({string.Join(" + ", items)})";
    }

    private static bool HAS_GENERATE_FORMATTER(INamedTypeSymbol type)
    {
        foreach (AttributeData attr in type.GetAttributes())
        {
            if (attr.AttributeClass?.Name == KnownNames.GenerateFormatterAttributeName)
            {
                return true;
            }
        }
        return false;
    }

    // 0 when any serialized member has no fixed size; BUILD_SIZE_EXPRESSION then sizes it member by member.
    private static int GET_SERIALIZED_MEMBERS_FIXED_SIZE(INamedTypeSymbol type)
    {
        int total = 0;
        foreach (ISymbol member in SerializationMember.Resolve(type))
        {
            int size = GET_FIXED_SIZE(GET_MEMBER_TYPE(member));
            if (size == 0)
            {
                return 0;
            }

            total += size;
        }
        return total;
    }
}
