// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

public sealed partial class PacketSchemaGenerator
{
    // The size of a type that takes the same number of bytes wherever it stands and on every platform, or 0.
    private static int GET_CONSTANT_SIZE(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return GET_CONSTANT_SIZE(((INamedTypeSymbol)type).EnumUnderlyingType!);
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

        if (type.ContainingType is not null || type.ContainingNamespace?.ToDisplayString() != "System")
        {
            return 0;
        }

        return type.Name switch
        {
            KnownNames.HalfName => 2,
            KnownNames.DateOnlyName => 4,
            KnownNames.TimeSpanName or KnownNames.TimeOnlyName => 8,
            KnownNames.GuidName or KnownNames.DateTimeOffsetName or KnownNames.Int128Name or KnownNames.UInt128Name => 16,
            _ => 0,
        };
    }

    // The wire size of a value of this type when it does not depend on the value, or null. isMember is true where the
    // generated formatter writes the value itself; canName says which types the generated code can name.
    private static WireSize? GET_SIZE(ITypeSymbol type, Func<ITypeSymbol, bool> canName, bool isMember)
    {
        int constant = GET_CONSTANT_SIZE(type);
        if (constant > 0)
        {
            return new WireSize(constant);
        }

        // Every packet writes its header, so that size stays a number in the generated text.
        if (type.Name == KnownNames.PacketHeaderName
            && type.ContainingNamespace?.ToDisplayString() == KnownNames.PrimitivesNamespace
            && type.GetMembers("Size").OfType<IFieldSymbol>().FirstOrDefault()?.ConstantValue is int headerSize)
        {
            return new WireSize(headerSize);
        }

        // A [GenerateFormatter] struct is written member by member: no padding and no [SerializeIgnore] members.
        if (type.TypeKind == TypeKind.Struct && WireRules.HasGenerateFormatter(type))
        {
            WireSize total = default;
            foreach (ISymbol member in SerializationMember.Resolve(type))
            {
                if (GET_SIZE(GET_MEMBER_TYPE(member), canName, isMember: true) is not { } size)
                {
                    return null;
                }

                total += size;
            }

            return total;
        }

        // A tuple is written raw only as a member; anywhere else ValueTupleFormatter writes it item by item.
        return WireRules.IsWrittenRaw(type) && (isMember || !type.IsTupleType) ? GET_MEMORY_IMAGE_SIZE(type, canName) : null;
    }

    // The bytes of the type as it lies in memory, or null when the generated code cannot name it to ask for them.
    private static WireSize? GET_MEMORY_IMAGE_SIZE(ITypeSymbol type, Func<ITypeSymbol, bool> canName)
        => canName(type) ? WireSize.SizeOf(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)) : null;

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
        StringBuilder sb, ITypeSymbol type, string accessor, string indent, Func<ITypeSymbol, bool> canName,
        Func<ISymbol, ITypeSymbol, bool> canReach, int depth = 0, bool isMember = true, HashSet<ITypeSymbol>? expanding = null)
    {
        void Add(string size) => sb.Append(indent).Append("size += ").Append(size).AppendLine(";");

        // ---- Size known without the value ----
        if (GET_SIZE(type, canName, isMember) is { } size)
        {
            Add(size.ToString());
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
            if (GET_SIZE(inner, canName, isMember: false) is { } innerSize)
            {
                Add($"({accessor}.HasValue ? 1 + {innerSize} : 1)");
                return false;
            }

            Add("1");
            _ = sb.Append(indent).AppendLine($"if ({accessor}.HasValue)").Append(indent).AppendLine("{");
            bool innerLoops = EMIT_SIZE(sb, inner, $"{accessor}.Value", indent + "    ", canName, canReach, depth, isMember: false, expanding);
            _ = sb.Append(indent).AppendLine("}");
            return innerLoops;
        }

        // ---- Arrays ----
        if (type is IArrayTypeSymbol arrayType)
        {
            if (GET_SIZE(arrayType.ElementType, canName, isMember: false) is { } elemSize)
            {
                Add($"({accessor} is null ? 4 : 4 + ({accessor}.Length * {elemSize.AsFactor()}))");
                return false;
            }

            // A multidimensional array has no single index.
            EMIT_SIZE_LOOP(sb, [arrayType.ElementType], accessor, indent, canName, canReach, depth, arrayType.Rank == 1 ? "Length" : null, expanding);
            return true;
        }

        if (type is INamedTypeSymbol named)
        {
            // ---- ValueTuple ----
            if (IS_VALUE_TUPLE(named))
            {
                bool itemLoops = false;
                for (int i = 0; i < named.TypeArguments.Length; i++)
                {
                    itemLoops |= EMIT_SIZE(sb, named.TypeArguments[i], $"{accessor}.Item{i + 1}", indent, canName, canReach, depth, isMember: false, expanding);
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
                    if (GET_SIZE(args[0], canName, isMember: false) is { } elemSize)
                    {
                        Add($"({accessor} is null ? 4 : 4 + ({accessor}.Count * {elemSize.AsFactor()}))");
                        return false;
                    }

                    bool indexed = def is "System.Collections.Generic.List<T>" or "System.Collections.Generic.IReadOnlyList<T>";
                    EMIT_SIZE_LOOP(sb, args, accessor, indent, canName, canReach, depth, indexed ? "Count" : null, expanding);
                    return true;
                }

                // ImmutableArray<T>
                if (def == "System.Collections.Immutable.ImmutableArray<T>")
                {
                    if (GET_SIZE(args[0], canName, isMember: false) is { } elemSize)
                    {
                        Add($"({accessor}.IsDefault ? 4 : 4 + ({accessor}.Length * {elemSize.AsFactor()}))");
                        return false;
                    }

                    EMIT_SIZE_LOOP(sb, args, accessor, indent, canName, canReach, depth, "Length", expanding, present: "!{0}.IsDefault");
                    return true;
                }

                // Dictionary<TKey, TValue>
                if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                {
                    if (GET_SIZE(args[0], canName, isMember: false) is { } keySize
                        && GET_SIZE(args[1], canName, isMember: false) is { } valueSize)
                    {
                        Add($"({accessor} is null ? 4 : 4 + ({accessor}.Count * ({keySize} + {valueSize})))");
                        return false;
                    }

                    EMIT_SIZE_LOOP(sb, args, accessor, indent, canName, canReach, depth, countProperty: null, expanding);
                    return true;
                }

                // Memory<T> / ReadOnlyMemory<T>  (T must be unmanaged)
                if (def is "System.Memory<T>" or "System.ReadOnlyMemory<T>")
                {
                    // MemoryFormatter writes Unsafe.SizeOf<T>() bytes for every element, whatever T is.
                    int constant = GET_CONSTANT_SIZE(args[0]);
                    WireSize? element = constant > 0 ? new WireSize(constant)
                        : args[0].IsUnmanagedType ? GET_MEMORY_IMAGE_SIZE(args[0], canName)
                        : null;

                    // Unsupported element type — emit 4 (length-prefix only)
                    Add(element is { } elemSize ? $"(4 + ({accessor}.Length * {elemSize.AsFactor()}))" : "4");
                    return false;
                }
            }

            // ---- IPacket (concrete or polymorphic) ----
            if (IMPLEMENTSI_PACKET(named))
            {
                Add($"({accessor} is null ? 0 : {accessor}.Length)");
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
                elementLoops |= EMIT_SIZE(sb, tuple.TupleElements[i].Type, $"{accessor}.Item{i + 1}", indent, canName, canReach, depth, expanding: expanding);
            }
            return elementLoops;
        }

        expanding ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        if (members.Any(m => !canReach(m, type)) || !expanding.Add(type))
        {
            // The members cannot be inlined: the getter cannot read one of them (another assembly's internals), or the
            // type holds itself (a tree node with a List of its own type). Measure this value at run time with the
            // formatter that writes it.
            string measured = WireSize.Measured(accessor, type).ToString();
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
            memberLoops |= EMIT_SIZE(sb, GET_MEMBER_TYPE(member), $"{accessor}.{SerializationMember.AccessName(member)}", memberIndent, canName, canReach, depth, expanding: expanding);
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
        StringBuilder sb, ITypeSymbol[] elemTypes, string accessor, string indent, Func<ITypeSymbol, bool> canName,
        Func<ISymbol, ITypeSymbol, bool> canReach, int depth, string? countProperty,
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
            _ = EMIT_SIZE(sb, elemTypes[i], element, body + "    ", canName, canReach, depth + 1, isMember: false, expanding);
        }

        _ = sb.Append(body).AppendLine("}");
        _ = sb.Append(indent).AppendLine("    }");
        _ = sb.Append(indent).AppendLine("}");
    }

    // The part of StaticSize a member adds, never more than what is written for it.
    // visiting holds the [GenerateFormatter] types being summed, so a type that contains itself adds nothing more.
    private static WireSize GET_MIN_SIZE(
        ITypeSymbol type, Func<ITypeSymbol, bool> canName, bool isMember = true, HashSet<ITypeSymbol>? visiting = null)
    {
        if (GET_SIZE(type, canName, isMember) is { } known)
        {
            return known;
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
        {
            return new WireSize(1);
        }

        if (type is INamedTypeSymbol named && IMPLEMENTSI_PACKET(named))
        {
            return default;
        }

        // A tuple that cannot be named is counted item by item, which is closer than 1.
        if (type.IsTupleType && type is INamedTypeSymbol tuple)
        {
            WireSize size = default;
            for (int i = 0; i < tuple.TupleElements.Length; i++)
            {
                size += GET_MIN_SIZE(tuple.TupleElements[i].Type, canName, isMember: false, visiting);
            }

            return size;
        }

        // A raw struct that gets here cannot be named: it takes at least 1.
        if (WireRules.IsWrittenRaw(type))
        {
            return new WireSize(1);
        }

        // A nested [GenerateFormatter] class or struct is written member by member with no length prefix of its
        // own, so it can take fewer than four bytes (a single byte member is one byte on the wire).
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } formatted && WireRules.HasGenerateFormatter(formatted))
        {
            visiting ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (!visiting.Add(formatted))
            {
                return default;
            }

            WireSize size = default;
            foreach (ISymbol member in SerializationMember.Resolve(formatted))
            {
                size += GET_MIN_SIZE(GET_MEMBER_TYPE(member), canName, isMember: true, visiting);
            }

            _ = visiting.Remove(formatted);
            return size;
        }

        return new WireSize(4);
    }

    // Roslyn displays tuple types as "(T1, T2)", so match on IsTupleType rather than the display string.
    private static bool IS_VALUE_TUPLE(INamedTypeSymbol type)
        => type.IsTupleType && type.TypeArguments.Length is >= 2 and <= 5;
}
