// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Generators.Internal;

#pragma warning disable IDE0072 // Add missing cases

namespace Nalix.Analyzers.Generators;

public sealed partial class SerializeFormatterGenerator
{
    private static void Execute(SourceProductionContext context, ImmutableArray<SerializeFormatterModel> targets)
    {
        if (targets.IsDefaultOrEmpty)
        {
            return;
        }

        List<SerializeFormatterModel> registered = new(targets.Length);
        HashSet<string> enumTypes = new(StringComparer.Ordinal);
        HashSet<string> tupleTypes = new(StringComparer.Ordinal);
        HashSet<string> extraCollections = new(StringComparer.Ordinal);
        HashSet<string> dictionaryTypes = new(StringComparer.Ordinal);
        Dictionary<string, ClosedGenericRegistration> closedGenerics = new(StringComparer.Ordinal);
        HashSet<string> nullableValueTypes = new(StringComparer.Ordinal);
        HashSet<string> seenTypes = new(StringComparer.Ordinal);
        string generatedNamespace = null!;

        foreach (SerializeFormatterModel m in targets)
        {
            // Every attributed part of a partial type yields the same model; emit it (and its diagnostic) once,
            // or AddSource throws on the repeated hint name and the generator produces nothing.
            if (!seenTypes.Add(m.FullTypeName))
            {
                continue;
            }

            if (m.Diagnostic != null)
            {
                context.ReportDiagnostic(m.Diagnostic);
            }
            if (!string.IsNullOrEmpty(m.SourceCode))
            {
                registered.Add(m);
                generatedNamespace ??= m.GeneratedNamespace!;
                foreach (string e in m.EnumTypes)
                {
                    _ = enumTypes.Add(e);
                }

                foreach (string t in m.TupleArgs)
                {
                    _ = tupleTypes.Add(t);
                }

                foreach (string c in m.ExtraCollectionElementTypes)
                {
                    _ = extraCollections.Add(c);
                }

                foreach (string d in m.DictionaryTypes)
                {
                    _ = dictionaryTypes.Add(d);
                }

                foreach (ClosedGenericRegistration cg in m.ClosedGenerics)
                {
                    closedGenerics[cg.FullTypeName] = cg;
                }

                foreach (string n in m.NullableValueTypes)
                {
                    _ = nullableValueTypes.Add(n);
                }

                context.AddSource($"{m.HintName}.g.cs", SourceText.From(m.SourceCode, Encoding.UTF8));
            }
        }

        if (registered.Count == 0)
        {
            return;
        }

        GenerateBootstrapper(context, registered, enumTypes, tupleTypes, extraCollections, dictionaryTypes, closedGenerics.Values, nullableValueTypes, generatedNamespace);
    }

    private static bool ImplementsFixedSizeSerializable(ITypeSymbol type)
    {
        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            if (iface.Name == KnownNames.IFixedSizeSerializableName &&
                iface.ContainingNamespace?.ToDisplayString() == KnownNames.SerializationAbstractionsNamespace)
            {
                return true;
            }
        }
        return false;
    }

    private static readonly SymbolDisplayFormat s_fullyQualifiedNullableFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static string GetTypeName(ITypeSymbol type) => type.ToDisplayString(s_fullyQualifiedNullableFormat);

    private static string GetTypeParametersDecl(INamedTypeSymbol symbol)
        => $"<{string.Join(", ", GetAllTypeParameters(symbol).Select(static tp => tp.Name))}>";

    /// <summary>
    /// Returns the type parameters of <paramref name="symbol"/> and of every type it is nested in, outermost first:
    /// a type nested in a generic class is generic through its container, so its formatter must declare those too.
    /// </summary>
    private static IEnumerable<ITypeParameterSymbol> GetAllTypeParameters(INamedTypeSymbol symbol)
        => GetContainingChain(symbol).SelectMany(static t => t.TypeParameters);

    /// <summary>
    /// Returns the type arguments of <paramref name="symbol"/> and of every type it is nested in, outermost first,
    /// in the same order as <see cref="GetAllTypeParameters"/>.
    /// </summary>
    private static IEnumerable<ITypeSymbol> GetAllTypeArguments(INamedTypeSymbol symbol)
        => GetContainingChain(symbol).SelectMany(static t => t.TypeArguments);

    private static Stack<INamedTypeSymbol> GetContainingChain(INamedTypeSymbol symbol)
    {
        Stack<INamedTypeSymbol> chain = new();
        for (INamedTypeSymbol? current = symbol; current is not null; current = current.ContainingType)
        {
            chain.Push(current);
        }

        return chain;
    }

    private static string GetTypeParameterConstraints(INamedTypeSymbol symbol)
    {
        StringBuilder sb = new();
        foreach (ITypeParameterSymbol tp in GetAllTypeParameters(symbol))
        {
            List<string> parts = [];
            if (tp.HasReferenceTypeConstraint)
            {
                parts.Add(tp.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated ? "class?" : "class");
            }
            else if (tp.HasUnmanagedTypeConstraint)
            {
                parts.Add("unmanaged");
            }
            else if (tp.HasValueTypeConstraint)
            {
                parts.Add("struct");
            }
            else if (tp.HasNotNullConstraint)
            {
                parts.Add("notnull");
            }

            foreach (ITypeSymbol c in tp.ConstraintTypes)
            {
                parts.Add(GetTypeName(c));
            }

            if (tp.HasConstructorConstraint)
            {
                parts.Add("new()");
            }

            if (parts.Count > 0)
            {
                _ = sb.Append($" where {tp.Name} : {string.Join(", ", parts)}");
            }
        }
        return sb.ToString();
    }

    private static string GetFormatterName(ITypeSymbol type)
    {
        // Nesting levels and namespace parts are joined with '_', so an '_' already in a name is doubled first: without
        // that, Outer.Inner and a type named Outer_Inner in the same namespace got the same formatter (and hint) name,
        // AddSource threw on the second one, and the generator dropped all of its output.
        Stack<string> names = new();
        ITypeSymbol? current = type;
        while (current is not null)
        {
            names.Push(current.MetadataName.Replace("_", "__").Replace('`', '_').Replace('.', '_').Replace('+', '_'));
            current = current.ContainingType;
        }

        // A namespace part named with a keyword is displayed with its verbatim '@' prefix, which can appear neither in
        // the middle of the formatter's name nor in its hint name.
        string nsPrefix = type.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString().Replace("@", string.Empty).Replace("_", "__").Replace('.', '_') + "_"
            : string.Empty;
        return $"{nsPrefix}{string.Join("_", names)}";
    }

    private static string GenerateSerializeBody(List<ISymbol> members, FormatterFieldRegistry fieldRegistry)
    {
        StringBuilder code = new(members.Count * 64);

        foreach (ISymbol m in members)
        {
            ITypeSymbol type = GetSymbolType(m);

            if (type.TypeKind == TypeKind.Enum)
            {
                _ = code.AppendLine($"        writer.WriteEnum(value.{SerializationMember.AccessName(m)});");
            }
            else if (IsNullableValueType(type))
            {
                // Nullable<T> where T is a value type — route through FormatterProvider
                string fmtType = GetTypeName(type);
                string fld = fieldRegistry.GetOrAddField(fmtType);
                _ = code.AppendLine($"        ({fld} ??= FormatterProvider.Get<{fmtType}>()).Serialize(ref writer, value.{SerializationMember.AccessName(m)}!);");
            }
            else if (CanUseDirectUnmanagedSerialization(type))
            {
                // Custom unmanaged struct (without [GenerateFormatter] or special wire format)
                _ = code.AppendLine($"        writer.WriteUnmanaged(value.{SerializationMember.AccessName(m)});");
            }
            else if (IsDedicatedPrimitiveSpecialType(type))
            {
                // Primitive types (byte, int, bool, float, double, char...)
                _ = code.AppendLine($"        writer.Write(value.{SerializationMember.AccessName(m)});");
            }
            else
            {
                // string + complex types + reference types
                string fmtType = GetTypeName(type);
                string fld = fieldRegistry.GetOrAddField(fmtType);
                _ = code.AppendLine($"        ({fld} ??= FormatterProvider.Get<{fmtType}>()).Serialize(ref writer, value.{SerializationMember.AccessName(m)}!);");
            }
        }

        return code.ToString();
    }

    private static string GenerateReadExpression(ITypeSymbol type, FormatterFieldRegistry fieldRegistry)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return $"reader.{GetEnumReadMethod(type)}<{GetTypeName(type)}>()";
        }

        if (IsNullableValueType(type))
        {
            string fmtType = GetTypeName(type);
            string fld = fieldRegistry.GetOrAddField(fmtType);
            return $"({fld} ??= FormatterProvider.Get<{fmtType}>()).Deserialize(ref reader)";
        }

        if (GetPrimitiveReadMethod(type) is { } primitiveReadMethod)
        {
            return $"reader.{primitiveReadMethod}()";
        }

        if (CanUseDirectUnmanagedSerialization(type))
        {
            return $"reader.ReadUnmanaged<{GetTypeName(type)}>()";
        }

        string complexType = GetTypeName(type);
        string complexField = fieldRegistry.GetOrAddField(complexType);
        return $"({complexField} ??= FormatterProvider.Get<{complexType}>()).Deserialize(ref reader)";
    }

    private static string GenerateAssignmentBody(
        List<ISymbol> members,
        string targetName,
        FormatterFieldRegistry fieldRegistry,
        bool isFillContext = false,
        bool includeInitOnly = false)
    {
        StringBuilder code = new(members.Count * 80);

        for (int i = 0; i < members.Count; i++)
        {
            ISymbol m = members[i];
            if (!IsReadableForAssignment(m, includeInitOnly))
            {
                // Serialize writes this member; consume its bytes so the members after it stay in sync.
                _ = code.AppendLine($"        _ = {GenerateReadExpression(GetSymbolType(m), fieldRegistry)};");
                continue;
            }

            ITypeSymbol type = GetSymbolType(m);
            string memberAccess = $"{targetName}.{SerializationMember.AccessName(m)}";

            if (type.TypeKind == TypeKind.Enum)
            {
                _ = code.AppendLine($"        {memberAccess} = reader.{GetEnumReadMethod(type)}<{GetTypeName(type)}>();");
            }
            else if (IsNullableValueType(type))
            {
                // Nullable<T> where T is a value type — route through FormatterProvider
                string fmtType = GetTypeName(type);
                string fld = fieldRegistry.GetOrAddField(fmtType);
                _ = code.AppendLine($"        {memberAccess} = ({fld} ??= FormatterProvider.Get<{fmtType}>()).Deserialize(ref reader);");
            }
            else if (GetPrimitiveReadMethod(type) is { } primitiveReadMethod)
            {
                // Primitive types
                _ = code.AppendLine($"        {memberAccess} = reader.{primitiveReadMethod}();");
            }
            else if (CanUseDirectUnmanagedSerialization(type))
            {
                // Custom unmanaged struct
                _ = code.AppendLine($"        {memberAccess} = reader.ReadUnmanaged<{GetTypeName(type)}>();");
            }
            else
            {
                // Complex types + string + array + reference types
                string fmtType = GetTypeName(type);
                string fld = fieldRegistry.GetOrAddField(fmtType);
                if (isFillContext && type.IsReferenceType && type.SpecialType != SpecialType.System_String && type.TypeKind != TypeKind.Array)
                {
                    _ = code.AppendLine($"        if ({memberAccess} is not null && ({fld} ??= FormatterProvider.Get<{fmtType}>()) is IFillableFormatter<{fmtType}> __fillable_{i})");
                    _ = code.AppendLine("        {");
                    _ = code.AppendLine($"            __fillable_{i}.Fill(ref reader, {memberAccess});");
                    _ = code.AppendLine("        }");
                    _ = code.AppendLine("        else");
                    _ = code.AppendLine("        {");
                    _ = code.AppendLine($"            {memberAccess} = ({fld} ??= FormatterProvider.Get<{fmtType}>()).Deserialize(ref reader);");
                    _ = code.AppendLine("        }");
                }
                else
                {
                    _ = code.AppendLine($"        {memberAccess} = ({fld} ??= FormatterProvider.Get<{fmtType}>()).Deserialize(ref reader);");
                }
            }
        }
        return code.ToString();
    }

    private static bool CanUseDirectUnmanagedSerialization(ITypeSymbol type)
        => type.IsUnmanagedType
        && type.TypeKind == TypeKind.Struct
        && type.SpecialType != SpecialType.System_Decimal
        && !IsDateTimeOffset(type)
        && !HasGenerateFormatterAttribute(type);

    private static bool IsDateTimeOffset(ITypeSymbol type)
        => type.Name == KnownNames.DateTimeOffsetName
        && type.ContainingNamespace?.ToDisplayString() == "System";

    private static bool IsDedicatedPrimitiveSpecialType(ITypeSymbol type) => GetPrimitiveReadMethod(type) is not null;

    /// <summary>
    /// Returns true if <paramref name="type"/> is Nullable&lt;T&gt; where T is a value type.
    /// Nullable&lt;T&gt; is a struct and satisfies IsUnmanagedType, but WriteUnmanaged/ReadUnmanaged
    /// reject it because Nullable&lt;T&gt; doesn't satisfy the unmanaged constraint.
    /// </summary>
    private static bool IsNullableValueType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && named.TypeArguments.Length == 1)
        {
            return named.TypeArguments[0].IsValueType;
        }
        return false;
    }

    private static string GetEnumReadMethod(ITypeSymbol type)
    {
        SpecialType? underlying = ((INamedTypeSymbol)type).EnumUnderlyingType?.SpecialType;
        return underlying switch
        {
            SpecialType.System_SByte => "ReadEnumSByte",
            SpecialType.System_Byte => "ReadEnumByte",
            SpecialType.System_Int16 => "ReadEnumInt16",
            SpecialType.System_UInt16 => "ReadEnumUInt16",
            SpecialType.System_Int32 => "ReadEnumInt32",
            SpecialType.System_Int64 => "ReadEnumInt64",
            SpecialType.System_UInt64 => "ReadEnumUInt64",
            SpecialType.System_UInt32 or _ => "ReadEnumUInt32"
        };
    }

    private static string? GetPrimitiveReadMethod(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Char => "ReadChar",
        SpecialType.System_Byte => "ReadByte",
        SpecialType.System_SByte => "ReadSByte",
        SpecialType.System_Boolean => "ReadBoolean",
        SpecialType.System_Int16 => "ReadInt16",
        SpecialType.System_Int32 => "ReadInt32",
        SpecialType.System_Int64 => "ReadInt64",
        SpecialType.System_UInt16 => "ReadUInt16",
        SpecialType.System_UInt32 => "ReadUInt32",
        SpecialType.System_UInt64 => "ReadUInt64",
        SpecialType.System_Single => "ReadSingle",
        SpecialType.System_Double => "ReadDouble",
        _ => null
    };

    private static ITypeSymbol GetSymbolType(ISymbol symbol) => symbol is IPropertySymbol p ? p.Type : ((IFieldSymbol)symbol).Type;

    private static void GenerateBootstrapper(
        SourceProductionContext context,
        List<SerializeFormatterModel> registered,
        HashSet<string> enumTypes,
        HashSet<string> tupleTypes,
        HashSet<string> extraCollections,
        HashSet<string> dictionaryTypes,
        IEnumerable<ClosedGenericRegistration> closedGenerics,
        HashSet<string> nullableValueTypes,
        string generatedNamespace)
    {
        List<ClosedGenericRegistration> closedGenericList = [.. closedGenerics.OrderBy(static c => c.FullTypeName, StringComparer.Ordinal)];
        int totalEntries = registered.Count;
        StringBuilder sb = new((totalEntries * 120) + (enumTypes.Count * 80) + (tupleTypes.Count * 80) + 512);
        _ = sb.AppendLine("using System.Runtime.CompilerServices;");
        _ = sb.AppendLine();
        _ = sb.AppendLine("#pragma warning disable CA2255");
        _ = sb.AppendLine("#pragma warning disable IDE0240");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();
        _ = sb.AppendLine($"namespace {generatedNamespace};");
        _ = sb.AppendLine();

        // ── SerializeFormatterGenerated bootstrapper ──
        _ = sb.AppendLine("internal static class SerializeFormatterGenerated");
        _ = sb.AppendLine("{");
        _ = sb.AppendLine("    [ModuleInitializer]");
        _ = sb.AppendLine("    public static void Initialize()");
        _ = sb.AppendLine("    {");

        string providerPrefix = $"global::{KnownNames.LiteSerializerNamespace}.{KnownNames.FormatterProviderName}";

        if (enumTypes.Count > 0)
        {
            // ── Step 1: Register enum formatter families BEFORE DTO formatters.
            // This ensures FormatterProvider.Get<List<MyEnum>>(), Get<MyEnum[]>(),
            // Get<Dictionary<string, MyEnum>>(), etc. all resolve correctly
            // when the generated DTO formatter is constructed.
            foreach (string enumFullName in enumTypes.OrderBy(e => e, StringComparer.Ordinal))
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterAllFormatters<{enumFullName}>();");
            }
            _ = sb.AppendLine();
        }

        if (tupleTypes.Count > 0)
        {
            // ── Step 1b: Register ValueTuple formatters that contain enum or complex types.
            // These are composite types that RegisterAllFormatters cannot handle.
            foreach (string tupleArgs in tupleTypes.OrderBy(t => t, StringComparer.Ordinal))
            {
                // Build type arguments for RegisterTuple<T1, T2, ...>() call
                _ = sb.AppendLine($"        {providerPrefix}.RegisterTuple<{tupleArgs}>();");
            }
            _ = sb.AppendLine();
        }

        // ── Step 2: Register generated DTO formatters ──
        foreach (SerializeFormatterModel r in registered)
        {
            if (!r.IsGeneric)
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterGenerated(new {r.FormatterFullName}());");
            }
        }

        foreach (ClosedGenericRegistration cg in closedGenericList)
        {
            _ = sb.AppendLine($"        {providerPrefix}.RegisterGenerated(new {cg.FormatterConstructionExpr}());");
        }

        // ── Step 3: Register List<T> and T[] formatters for class types, plus nested/extended collections & dictionaries ──
        foreach (SerializeFormatterModel r in registered)
        {
            if (!r.IsGeneric && r.IsClass)
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterCollectionFormatters<{r.FullTypeName}>();");
            }
        }

        foreach (ClosedGenericRegistration cg in closedGenericList)
        {
            if (cg.IsClass)
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterCollectionFormatters<{cg.FullTypeName}>();");
            }
            else
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterExtraCollections<{cg.FullTypeName}>();");
            }
        }

        if (extraCollections.Count > 0)
        {
            _ = sb.AppendLine();
            _ = sb.AppendLine("        // ── Auto-register nested/extended collection formatters ──");
            foreach (string elemType in extraCollections.OrderBy(static e => e, StringComparer.Ordinal))
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterExtraCollections<{elemType}>();");
            }
        }

        if (dictionaryTypes.Count > 0)
        {
            _ = sb.AppendLine();
            _ = sb.AppendLine("        // ── Auto-register dictionary formatters ──");
            foreach (string kvArgs in dictionaryTypes.OrderBy(static d => d, StringComparer.Ordinal))
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterDictionary<{kvArgs}>();");
            }
        }

        if (nullableValueTypes.Count > 0)
        {
            _ = sb.AppendLine();
            _ = sb.AppendLine("        // ── Auto-register nullable formatters for generated structs and tuples ──");
            foreach (string underlying in nullableValueTypes.OrderBy(static n => n, StringComparer.Ordinal))
            {
                _ = sb.AppendLine($"        {providerPrefix}.RegisterNullable<{underlying}>();");
            }
        }

        _ = sb.AppendLine("    }");
        _ = sb.AppendLine("}");
        _ = sb.AppendLine();

        // ── GeneratedFormatterRegistry for runtime lookup ──
        _ = sb.AppendLine("internal static partial class GeneratedFormatterRegistry");
        _ = sb.AppendLine("{");
        _ = sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        _ = sb.AppendLine($"    internal static bool TryGet<T>(out global::{KnownNames.LiteSerializerNamespace}.IFormatter<T>? formatter)");
        _ = sb.AppendLine("    {");

        foreach (SerializeFormatterModel r in registered)
        {
            if (r.IsGeneric)
            {
                continue;
            }

            _ = sb.AppendLine($"        if (typeof(T) == typeof({r.FullTypeName}))");
            _ = sb.AppendLine("        {");
            _ = sb.AppendLine($"            formatter = (global::{KnownNames.LiteSerializerNamespace}.IFormatter<T>)(object)new {r.FormatterFullName}();");
            _ = sb.AppendLine("            return true;");
            _ = sb.AppendLine("        }");
        }

        foreach (ClosedGenericRegistration cg in closedGenericList)
        {
            _ = sb.AppendLine($"        if (typeof(T) == typeof({cg.FullTypeName}))");
            _ = sb.AppendLine("        {");
            _ = sb.AppendLine($"            formatter = (global::{KnownNames.LiteSerializerNamespace}.IFormatter<T>)(object)new {cg.FormatterConstructionExpr}();");
            _ = sb.AppendLine("            return true;");
            _ = sb.AppendLine("        }");
        }

        _ = sb.AppendLine();
        _ = sb.AppendLine("        formatter = default;");
        _ = sb.AppendLine("        return false;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine("}");

        context.AddSource("SerializeFormatterGenerated.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }
}
