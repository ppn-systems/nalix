// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Linq;
using System.Text;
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
        // EMIT_SIZE emits as Unsafe.SizeOf; any other tuple, and any tuple inside T?,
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
        // (Range, Complex, KeyValuePair<,>, ...). EMIT_SIZE sizes these at runtime.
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

    // Emits the statements of the Length getter that add the wire size of the value at accessor to `size`. A value
    // whose size is one expression takes one line; a collection takes a loop, so that nothing is allocated (a lambda
    // would capture the packet). depth numbers the locals of nested blocks.
    // isMember is true only where the generated formatter writes the value itself. Anywhere else
    // (inside T?, a collection, a dictionary or another tuple) a tuple goes through ValueTupleFormatter,
    // which writes item by item with no padding.
    // Returns true when a loop was written, for the value itself or for something inside it.
    private static bool EMIT_SIZE(
        StringBuilder sb, ITypeSymbol type, string accessor, string indent,
        int depth = 0, bool isMember = true, HashSet<ITypeSymbol>? expanding = null)
    {
        void Add(string size) => sb.Append(indent).Append("size += ").Append(size).AppendLine(";");

        // ---- Fixed-size shortcut ----
        int fixedSize = GET_FIXED_SIZE(type);
        if (fixedSize > 0)
        {
            Add(fixedSize.ToString());
            return false;
        }

        // ---- string ----
        if (type.SpecialType == SpecialType.System_String)
        {
            Add($"({accessor} is null ? 4 : 4 + global::System.Text.Encoding.UTF8.GetByteCount({accessor}))");
            return false;
        }

        // ---- BufferLease (length prefix + pooled bytes) ----
        if (IS_BUFFER_LEASE(type))
        {
            Add($"({accessor} is null ? 4 : 4 + {accessor}.Length)");
            return false;
        }

        // ---- Nullable<T> ----
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableNamed)
        {
            ITypeSymbol inner = nullableNamed.TypeArguments[0];
            int innerFixed = GET_FIXED_SIZE(inner);
            if (innerFixed > 0)
            {
                Add($"({accessor}.HasValue ? 1 + {innerFixed} : 1)");
                return false;
            }

            Add("1");
            _ = sb.Append(indent).AppendLine($"if ({accessor}.HasValue)").Append(indent).AppendLine("{");
            bool innerLoops = EMIT_SIZE(sb, inner, $"{accessor}.Value", indent + "    ", depth, isMember: false, expanding);
            _ = sb.Append(indent).AppendLine("}");
            return innerLoops;
        }

        // ---- Arrays ----
        if (type is IArrayTypeSymbol arrayType)
        {
            int elemFixed = GET_FIXED_SIZE(arrayType.ElementType);
            if (elemFixed > 0)
            {
                Add($"({accessor} is null ? 4 : 4 + ({accessor}.Length * {elemFixed}))");
                return false;
            }

            // A multidimensional array has no single index.
            EMIT_SIZE_LOOP(sb, [arrayType.ElementType], accessor, indent, depth, arrayType.Rank == 1 ? "Length" : null, expanding);
            return true;
        }

        if (type is INamedTypeSymbol named)
        {
            // ---- ValueTuple ----
            if (IS_VALUE_TUPLE(named))
            {
                // The formatter writes an all-unmanaged tuple member with WriteUnmanaged.
                if (named.IsUnmanagedType && isMember)
                {
                    Add($"global::System.Runtime.CompilerServices.Unsafe.SizeOf<{named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()");
                    return false;
                }

                bool itemLoops = false;
                for (int i = 0; i < named.TypeArguments.Length; i++)
                {
                    itemLoops |= EMIT_SIZE(sb, named.TypeArguments[i], $"{accessor}.Item{i + 1}", indent, depth, isMember: false, expanding);
                }
                return itemLoops;
            }

            if (named.IsGenericType)
            {
                ITypeSymbol[] args = [.. named.TypeArguments];
                string def = named.OriginalDefinition.ToDisplayString();

                // List<T> / HashSet<T> / Queue<T> / Stack<T> / IReadOnlyList<T>
                if (def is "System.Collections.Generic.List<T>" or "System.Collections.Generic.HashSet<T>" or "System.Collections.Generic.Queue<T>" or "System.Collections.Generic.Stack<T>" or "System.Collections.Generic.IReadOnlyList<T>")
                {
                    int elemFixed = GET_FIXED_SIZE(args[0]);
                    if (elemFixed > 0)
                    {
                        Add($"({accessor} is null ? 4 : 4 + ({accessor}.Count * {elemFixed}))");
                        return false;
                    }

                    bool indexed = def is "System.Collections.Generic.List<T>" or "System.Collections.Generic.IReadOnlyList<T>";
                    EMIT_SIZE_LOOP(sb, args, accessor, indent, depth, indexed ? "Count" : null, expanding);
                    return true;
                }

                // ImmutableArray<T>
                if (def == "System.Collections.Immutable.ImmutableArray<T>")
                {
                    int elemFixed = GET_FIXED_SIZE(args[0]);
                    if (elemFixed > 0)
                    {
                        Add($"({accessor}.IsDefault ? 4 : 4 + ({accessor}.Length * {elemFixed}))");
                        return false;
                    }

                    EMIT_SIZE_LOOP(sb, args, accessor, indent, depth, "Length", expanding, present: "!{0}.IsDefault");
                    return true;
                }

                // Dictionary<TKey, TValue>
                if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                {
                    int keyFixed = GET_FIXED_SIZE(args[0]);
                    int valFixed = GET_FIXED_SIZE(args[1]);
                    if (keyFixed > 0 && valFixed > 0)
                    {
                        Add($"({accessor} is null ? 4 : 4 + ({accessor}.Count * ({keyFixed} + {valFixed})))");
                        return false;
                    }

                    EMIT_SIZE_LOOP(sb, args, accessor, indent, depth, countProperty: null, expanding);
                    return true;
                }

                // Memory<T> / ReadOnlyMemory<T>  (T must be unmanaged)
                if (def is "System.Memory<T>" or "System.ReadOnlyMemory<T>")
                {
                    int elemFixed = GET_FIXED_SIZE(args[0]);

                    // Unsupported element type — emit 4 (length-prefix only)
                    Add(elemFixed > 0 ? $"(4 + ({accessor}.Length * {elemFixed}))" : "4");
                    return false;
                }
            }

            // ---- IPacket (concrete or polymorphic) ----
            if (IMPLEMENTSI_PACKET(named))
            {
                Add($"({accessor} is null ? 0 : {accessor}.Length)");
                return false;
            }

            // ---- Unmanaged struct written raw (padding included) ----
            if (isMember && IS_RAW_UNMANAGED_STRUCT(named))
            {
                Add($"global::System.Runtime.CompilerServices.Unsafe.SizeOf<{named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()");
                return false;
            }
        }

        // ---- Custom Classes / Structs (Fallback) ----
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return false;
        }

        // Size the same members, in the same way, that the generated formatter serializes
        // (base-class members, internal/[SerializeOrder] members, [SerializeIgnore] honoured).
        List<ISymbol> members = SerializationMember.Resolve(type);

        if (members.Count == 0)
        {
            return false;
        }

        if (type.IsTupleType)
        {
            // ValueTuples have both named elements and Item1, Item2 aliases.
            // We use the underlying elements to ensure we only count each logical field once.
            INamedTypeSymbol tuple = (INamedTypeSymbol)type;
            bool elementLoops = false;
            for (int i = 0; i < tuple.TupleElements.Length; i++)
            {
                elementLoops |= EMIT_SIZE(sb, tuple.TupleElements[i].Type, $"{accessor}.Item{i + 1}", indent, depth, expanding: expanding);
            }
            return elementLoops;
        }

        expanding ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        if (!expanding.Add(type))
        {
            // The type holds itself (a tree node with a List of its own type): inlining its members again would
            // never end, so measure this value at run time with the formatter that writes it.
            string measured = $"global::{KnownNames.LiteSerializerNamespace}.{KnownNames.LiteSerializerName}.Serialize({accessor}).Length";
            Add(type.IsReferenceType ? $"({accessor} is null ? 0 : {measured})" : measured);
            return false;
        }

        string memberIndent = indent;
        if (type.IsReferenceType)
        {
            _ = sb.Append(indent).AppendLine($"if ({accessor} is not null)").Append(indent).AppendLine("{");
            memberIndent += "    ";
        }

        bool memberLoops = false;
        foreach (ISymbol member in members)
        {
            memberLoops |= EMIT_SIZE(sb, GET_MEMBER_TYPE(member), $"{accessor}.{SerializationMember.AccessName(member)}", memberIndent, depth, expanding: expanding);
        }

        if (type.IsReferenceType)
        {
            _ = sb.Append(indent).AppendLine("}");
        }

        _ = expanding.Remove(type);
        return memberLoops;
    }

    // Emits the 4-byte count and, when the collection is there, a loop over it: by index through countProperty, so
    // that an interface enumerator is never boxed, or else by foreach, whose enumerator is then a struct.
    // elemTypes holds the element type, or the key and value types of a dictionary.
    private static void EMIT_SIZE_LOOP(
        StringBuilder sb, ITypeSymbol[] elemTypes, string accessor, string indent, int depth, string? countProperty,
        HashSet<ITypeSymbol>? expanding, string present = "{0} is not null")
    {
        string source = $"_c{depth}";
        string item = $"_e{depth}";
        string index = $"_i{depth}";
        string body = indent + "        ";

        _ = sb.Append(indent).AppendLine("size += 4;");
        _ = sb.Append(indent).AppendLine("{");
        _ = sb.Append(indent).AppendLine($"    var {source} = {accessor};");
        _ = sb.Append(indent).AppendLine($"    if ({string.Format(present, source)})");
        _ = sb.Append(indent).AppendLine("    {");
        if (countProperty is null)
        {
            _ = sb.Append(body).AppendLine($"foreach (var {item} in {source})").Append(body).AppendLine("{");
        }
        else
        {
            _ = sb.Append(body).AppendLine($"for (int {index} = 0; {index} < {source}.{countProperty}; {index}++)").Append(body).AppendLine("{");
            _ = sb.Append(body).AppendLine($"    var {item} = {source}[{index}];");
        }

        for (int i = 0; i < elemTypes.Length; i++)
        {
            string element = elemTypes.Length == 1 ? item : $"{item}.{(i == 0 ? "Key" : "Value")}";
            _ = EMIT_SIZE(sb, elemTypes[i], element, body + "    ", depth + 1, isMember: false, expanding);
        }

        _ = sb.Append(body).AppendLine("}");
        _ = sb.Append(indent).AppendLine("    }");
        _ = sb.Append(indent).AppendLine("}");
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

    // Roslyn displays tuple types as "(T1, T2)", so match on IsTupleType rather than the display string.
    private static bool IS_VALUE_TUPLE(INamedTypeSymbol type)
        => type.IsTupleType && type.TypeArguments.Length is >= 2 and <= 5;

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

    // 0 when any serialized member has no fixed size; EMIT_SIZE then sizes it member by member.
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
