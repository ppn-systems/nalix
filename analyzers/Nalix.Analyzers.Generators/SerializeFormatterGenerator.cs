// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

/// <inheritdoc/>
[Generator]
public sealed partial class SerializeFormatterGenerator : IIncrementalGenerator
{
    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<SerializeFormatterModel> provider = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node is TypeDeclarationSyntax { AttributeLists.Count: > 0 } tds &&
                    (tds is ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax) &&
                    !tds.Modifiers.Any(static m =>
                        m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AbstractKeyword) ||
                        m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword)),
                transform: static (ctx, _) => GetSemanticTarget(ctx))
            .Where(static m => m.FullTypeName != null);

        context.RegisterSourceOutput(provider.Collect(), Execute);
    }

    private sealed class CollectedMetadata
    {
        public HashSet<ITypeSymbol> EnumTypes { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<INamedTypeSymbol> TupleTypes { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<ITypeSymbol> ExtraCollectionElements { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<(ITypeSymbol Key, ITypeSymbol Value)> DictionaryTypes { get; } = new(PairComparer.Instance);
        public HashSet<INamedTypeSymbol> ClosedGenericDtos { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<ITypeSymbol> NullableValueTypes { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<ITypeSymbol> Visited { get; } = new(SymbolEqualityComparer.Default);

        private sealed class PairComparer : IEqualityComparer<(ITypeSymbol Key, ITypeSymbol Value)>
        {
            public static readonly PairComparer Instance = new();
            public bool Equals((ITypeSymbol Key, ITypeSymbol Value) x, (ITypeSymbol Key, ITypeSymbol Value) y)
                => SymbolEqualityComparer.Default.Equals(x.Key, y.Key) && SymbolEqualityComparer.Default.Equals(x.Value, y.Value);
            public int GetHashCode((ITypeSymbol Key, ITypeSymbol Value) obj)
                => unchecked((SymbolEqualityComparer.Default.GetHashCode(obj.Key) * 397) ^ SymbolEqualityComparer.Default.GetHashCode(obj.Value));
        }
    }

    /// <summary>
    /// Recursively collects all enum types, ValueTuples of up to five items,
    /// nested/extended collection element types, dictionaries, and closed generic DTOs used within a type symbol.
    /// Handles: direct enum, Nullable&lt;Enum&gt;, arrays, List&lt;T&gt;, IReadOnlyList&lt;T&gt;,
    /// ImmutableArray&lt;T&gt;, HashSet&lt;T&gt;, Queue&lt;T&gt;, Stack&lt;T&gt;, Dictionary&lt;K,V&gt;,
    /// ValueTuple, Memory&lt;T&gt;, ReadOnlyMemory&lt;T&gt;, and closed generic DTOs.
    /// </summary>
    private static void CollectTypeMetadata(ITypeSymbol type, CollectedMetadata meta)
    {
        if (type.TypeKind == TypeKind.TypeParameter)
        {
            return;
        }

        // Direct enum
        if (type.TypeKind == TypeKind.Enum)
        {
            _ = meta.EnumTypes.Add(type);
            return;
        }

        // Nullable<T>
        if (type is INamedTypeSymbol namedNullable &&
            namedNullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            namedNullable.TypeArguments.Length == 1)
        {
            ITypeSymbol underlying = namedNullable.TypeArguments[0];
            if (NeedsNullableRegistration(underlying))
            {
                _ = meta.NullableValueTypes.Add(underlying);
            }

            CollectTypeMetadata(underlying, meta);
            return;
        }

        // Arrays: T[]
        if (type is IArrayTypeSymbol arrayType)
        {
            ITypeSymbol elem = arrayType.ElementType;
            CollectTypeMetadata(elem, meta);
            if (NeedsExtraCollectionRegistration(elem))
            {
                _ = meta.ExtraCollectionElements.Add(elem);
            }
            return;
        }

        // Named generic types: List<T>, Dictionary<K,V>, etc.
        if (type is INamedTypeSymbol named)
        {
            if (named.IsGenericType && !named.IsUnboundGenericType &&
                HasGenerateFormatterAttribute(named.OriginalDefinition) &&
                !ContainsTypeParameter(named))
            {
                if (meta.ClosedGenericDtos.Add(named) && meta.Visited.Add(named))
                {
                    foreach (ISymbol member in SerializationMember.Resolve(named))
                    {
                        CollectTypeMetadata(GetSymbolType(member), meta);
                    }
                }
                return;
            }

            if (named.TypeArguments.IsDefaultOrEmpty)
            {
                return;
            }

            // Use OriginalDefinition for collection detection (it keeps the generic arity marker),
            // but use named (with type args) for ValueTuple detection since OriginalDefinition
            // returns "ValueTuple<,>" without type args.
            string origDefName = named.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (origDefName is
                "global::System.Collections.Generic.List<T>" or
                "global::System.Collections.Generic.IReadOnlyList<T>" or
                "global::System.Collections.Immutable.ImmutableArray<T>" or
                "global::System.Collections.Generic.HashSet<T>" or
                "global::System.Collections.Generic.Queue<T>" or
                "global::System.Collections.Generic.Stack<T>" or
                "global::System.Memory<T>" or
                "global::System.ReadOnlyMemory<T>")
            {
                ITypeSymbol elem = named.TypeArguments[0];
                CollectTypeMetadata(elem, meta);

                if (origDefName is not ("global::System.Memory<T>" or "global::System.ReadOnlyMemory<T>") &&
                    NeedsExtraCollectionRegistration(elem))
                {
                    _ = meta.ExtraCollectionElements.Add(elem);
                }

                // FormatterProvider pre-registers only List<T?> and T?[] for built-in value types and enums. The other
                // collections of a nullable value type come from RegisterNullable<T>(), which registers the whole family.
                if (origDefName is not ("global::System.Collections.Generic.List<T>" or "global::System.Memory<T>" or "global::System.ReadOnlyMemory<T>") &&
                    IsNullableValueType(elem) &&
                    !ContainsTypeParameter(elem))
                {
                    _ = meta.NullableValueTypes.Add(((INamedTypeSymbol)elem).TypeArguments[0]);
                }
                return;
            }

            // Dictionary<K,V>
            if (origDefName == "global::System.Collections.Generic.Dictionary<TKey, TValue>" && named.TypeArguments.Length == 2)
            {
                ITypeSymbol keyType = named.TypeArguments[0];
                ITypeSymbol valType = named.TypeArguments[1];
                CollectTypeMetadata(keyType, meta);
                CollectTypeMetadata(valType, meta);

                if (!ContainsTypeParameter(keyType) && !ContainsTypeParameter(valType))
                {
                    _ = meta.DictionaryTypes.Add((keyType, valType));
                }
                return;
            }

            // ValueTuple — use IsTupleType for reliable detection
            if (named.IsTupleType)
            {
                // A tuple is written through FormatterProvider whenever it is not written as raw bytes:
                // a member that is not all-unmanaged (a string item, for example), and also an
                // all-unmanaged tuple used as T?, as a collection or dictionary item, or inside another
                // tuple. FormatterProvider only pre-builds a few shapes, so register every tuple it can take.
                if (named.TypeArguments.Length <= 5 &&
                    !ContainsTypeParameter(named))
                {
                    _ = meta.TupleTypes.Add(named);
                }

                // Also recurse into nested tuples
                foreach (ITypeSymbol arg in named.TypeArguments)
                {
                    CollectTypeMetadata(arg, meta);
                }
                return;
            }
        }
    }

    /// <summary>
    /// Returns true for the underlying type of a <c>T?</c> member whose own formatter is registered
    /// elsewhere (a <c>[GenerateFormatter]</c> struct or a tuple of up to five items), but whose nullable
    /// formatter is not: FormatterProvider only pre-registers nullable formatters for built-in
    /// primitives and for types passed to RegisterAllFormatters (enums).
    /// </summary>
    private static bool NeedsNullableRegistration(ITypeSymbol underlying)
    {
        if (!underlying.IsValueType || underlying.TypeKind == TypeKind.Enum || ContainsTypeParameter(underlying))
        {
            return false;
        }

        if (HasGenerateFormatterAttribute(underlying) ||
            (underlying is INamedTypeSymbol { IsGenericType: true } closed && HasGenerateFormatterAttribute(closed.OriginalDefinition)))
        {
            return true;
        }

        // CollectTypeMetadata registers the formatter of every tuple of up to five items, so wrap it.
        return underlying is INamedTypeSymbol { IsTupleType: true } tuple &&
               tuple.TypeArguments.Length <= 5;
    }

    private static bool NeedsExtraCollectionRegistration(ITypeSymbol elem)
    {
        if (ContainsTypeParameter(elem))
        {
            return false;
        }

        // Built-in unmanaged primitives and string are already registered by FormatterProvider's static constructor;
        // enums have RegisterAllFormatters<TEnum>() called for them, EXCEPT non-trivial collections (e.g. List<MyEnum?>
        // is already in RegisterAllUnmanaged, whereas List<List<MyEnum>>, List<IReadOnlyList<...>>, List<StructDto>,
        // HashSet<ClassDto>, Queue<ClassDto>, Stack<ClassDto>, List<Dictionary<...>> need RegisterExtraCollections<E>()).
        if (elem.TypeKind == TypeKind.Enum ||
            elem.SpecialType == SpecialType.System_String ||
            IsNullableValueType(elem) ||
            IsBuiltInPreRegisteredType(elem))
        {
            return false;
        }

        // Struct DTOs (non-unmanaged or unmanaged user structs) and nested collections/dictionaries/tuples/classes.
        return true;
    }

    private static bool IsBuiltInPreRegisteredType(ITypeSymbol type)
    {
        if (type.SpecialType is
            SpecialType.System_Char or
            SpecialType.System_Byte or
            SpecialType.System_SByte or
            SpecialType.System_Int16 or
            SpecialType.System_Int32 or
            SpecialType.System_Int64 or
            SpecialType.System_UInt16 or
            SpecialType.System_UInt32 or
            SpecialType.System_UInt64 or
            SpecialType.System_Single or
            SpecialType.System_Double or
            SpecialType.System_Boolean or
            SpecialType.System_Decimal or
            SpecialType.System_DateTime or
            SpecialType.System_String)
        {
            return true;
        }

        string fq = type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return fq is "global::System.Half" or "global::System.Int128" or "global::System.UInt128"
            or "global::System.Guid" or "global::System.DateOnly" or "global::System.TimeSpan"
            or "global::System.TimeOnly" or "global::System.DateTimeOffset";
    }

    private static bool ContainsTypeParameter(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.TypeParameter)
        {
            return true;
        }

        if (type is IArrayTypeSymbol arr)
        {
            return ContainsTypeParameter(arr.ElementType);
        }

        // A type nested in a generic class carries its container's type arguments too.
        for (INamedTypeSymbol? named = type as INamedTypeSymbol; named is not null; named = named.ContainingType)
        {
            foreach (ITypeSymbol arg in named.TypeArguments)
            {
                if (ContainsTypeParameter(arg))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasGenerateFormatterAttribute(ITypeSymbol type)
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

    private sealed class FormatterFieldRegistry
    {
        private readonly Dictionary<string, string> _typeToField = new(StringComparer.Ordinal);
        private readonly List<(string FieldName, string TypeName)> _fields = [];

        public string GetOrAddField(string typeName)
        {
            if (!_typeToField.TryGetValue(typeName, out string? fieldName))
            {
                fieldName = $"s_fmt{_fields.Count}";
                _typeToField[typeName] = fieldName;
                _fields.Add((fieldName, typeName));
            }
            return fieldName;
        }

        public IReadOnlyList<(string FieldName, string TypeName)> Fields => _fields;
    }

    private static bool IS_READABLE_FROM_FORMATTER(ISymbol member, Compilation compilation) => member switch
    {
        IFieldSymbol field => compilation.IsSymbolAccessibleWithin(field, compilation.Assembly),
        IPropertySymbol { GetMethod: { } getter } => compilation.IsSymbolAccessibleWithin(getter, compilation.Assembly),
        _ => true,
    };

    private static SerializeFormatterModel GetSemanticTarget(GeneratorSyntaxContext context)
    {
        if (context.Node is not TypeDeclarationSyntax typeDef)
        {
            return default;
        }

        if (context.SemanticModel.GetDeclaredSymbol(typeDef) is not INamedTypeSymbol symbol)
        {
            return default;
        }

        if (!HasGenerateFormatterAttribute(symbol))
        {
            return default;
        }

        // A private, protected or private protected nested type (or one nested in it) cannot be named from the generated
        // top-level code (CS0122), as InstanceGenerator already handles: generate nothing for it.
        if (!context.SemanticModel.Compilation.IsSymbolAccessibleWithin(symbol, context.SemanticModel.Compilation.Assembly))
        {
            return default;
        }

        bool isClass = symbol.IsReferenceType;
        bool isRecord = symbol.IsRecord;
        bool isGeneric = symbol.IsGenericType;
        string typeName = GetTypeName(symbol);
        string baseFormatterName = $"{GetFormatterName(symbol)}Formatter";
        string genericTypeParamsDecl = isGeneric ? GetTypeParametersDecl(symbol) : "";
        string genericConstraints = isGeneric ? GetTypeParameterConstraints(symbol) : "";
        string formatterClassDeclName = $"{baseFormatterName}{genericTypeParamsDecl}";
        string hintName = baseFormatterName;
        string generatedNamespace = SourceGenNamespaces.Get(symbol);
        string formatterFullName = $"global::{generatedNamespace}.{KnownNames.FormatterName}.{formatterClassDeclName}";

        bool hasStaticCreate = isClass && HasStaticCreateMethod(symbol);
        bool hasParameterlessCtor = HasAccessibleParameterlessConstructor(symbol);
        IMethodSymbol? positionalCtor = null;

        List<ISymbol> members = SerializationMember.Resolve(symbol);

        // A private or protected member with [SerializeOrder] is serialized (the runtime formatter reads non-public
        // fields too), but the generated formatter is a separate class that cannot reach it (CS0122). Generate no
        // formatter for such a type, so it keeps the runtime formatter and the same wire layout instead of breaking the build.
        Compilation compilation = context.SemanticModel.Compilation;
        if (members.Any(m => !IS_READABLE_FROM_FORMATTER(m, compilation)))
        {
            return default;
        }

        bool hasInitOrRequiredMembers = members.Any(IsInitOnlyOrRequired);
        bool allMembersSettable = members.All(static m => IsReadableForAssignment(m, includeInitOnly: false));

        if (isClass && !isRecord && !hasStaticCreate && !hasInitOrRequiredMembers)
        {
            return new SerializeFormatterModel(
                hintName, "", typeName, formatterFullName, formatterClassDeclName, isClass, isGeneric, generatedNamespace,
                Diagnostic.Create(GeneratorDiagnosticDescriptors.MissingStaticCreateMethod, symbol.Locations[0], symbol.ToDisplayString()),
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty, ImmutableArray<ClosedGenericRegistration>.Empty,
                ImmutableArray<string>.Empty);
        }

        if (isClass && isRecord && !hasStaticCreate && !hasParameterlessCtor)
        {
            positionalCtor = FindMatchingPositionalConstructor(symbol, members);
        }
        else if (!isClass && (!hasParameterlessCtor || !allMembersSettable))
        {
            positionalCtor = FindMatchingPositionalConstructor(symbol, members);
        }
        else if (isClass && !isRecord && hasInitOrRequiredMembers && !hasParameterlessCtor)
        {
            // Init-only members can only be set in an object initializer, which needs a parameterless constructor this
            // class does not have, so build it through the constructor that takes its members, as for a record.
            positionalCtor = FindMatchingPositionalConstructor(symbol, members);
        }

        CollectedMetadata meta = new();
        foreach (ISymbol member in members)
        {
            CollectTypeMetadata(GetSymbolType(member), meta);
        }

        ImmutableArray<string> enumList = [.. meta.EnumTypes
            .Where(static e => !ContainsTypeParameter(e))
            .Select(static e => e.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            .OrderBy(static e => e, StringComparer.Ordinal)];

        ImmutableArray<string> tupleList = [.. meta.TupleTypes
            .Select(static t => string.Join(", ", t.TypeArguments.Select(static a => a.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))))
            .OrderBy(static e => e, StringComparer.Ordinal)];

        ImmutableArray<string> extraCollectionList = [.. meta.ExtraCollectionElements
            .Select(static e => e.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            .OrderBy(static e => e, StringComparer.Ordinal)];

        ImmutableArray<string> dictList = [.. meta.DictionaryTypes
            .Select(static kv => $"{kv.Key.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}, {kv.Value.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}")
            .OrderBy(static e => e, StringComparer.Ordinal)];

        ImmutableArray<ClosedGenericRegistration> closedGenerics = [.. meta.ClosedGenericDtos
            .Select(static dto =>
            {
                string dtoNs = SourceGenNamespaces.Get(dto.OriginalDefinition);
                string fmtBase = $"{GetFormatterName(dto.OriginalDefinition)}Formatter";
                string args = string.Join(", ", GetAllTypeArguments(dto).Select(static a => a.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
                string fmtExpr = $"global::{dtoNs}.{KnownNames.FormatterName}.{fmtBase}<{args}>";
                return new ClosedGenericRegistration(dto.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), fmtExpr, dto.IsReferenceType);
            })
            .OrderBy(static c => c.FullTypeName, StringComparer.Ordinal)];

        ImmutableArray<string> nullableList = [.. meta.NullableValueTypes
            .Select(static n => n.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            .OrderBy(static e => e, StringComparer.Ordinal)];

        bool useObjectInitializerForDeserialize = hasInitOrRequiredMembers || (!hasStaticCreate && hasParameterlessCtor);
        bool usePositionalCtor = positionalCtor is not null && (!allMembersSettable || (!hasParameterlessCtor && (!hasStaticCreate || hasInitOrRequiredMembers)));

        // Build method bodies first so FormatterFieldRegistry collects all cached static fields needed.
        FormatterFieldRegistry fieldRegistry = new();
        string serializeBody = GenerateSerializeBody(members, fieldRegistry);

        string deserializeBody;
        string? fillBody = null;

        if (isClass && hasStaticCreate && allMembersSettable && !usePositionalCtor)
        {
            fillBody = GenerateAssignmentBody(members, "value", fieldRegistry, isFillContext: true, includeInitOnly: false);
            deserializeBody =
                $"        if (reader.IsFailed) return null!;\r\n" +
                $"        {typeName} instance = {typeName}.Create();\r\n" +
                $"        this.Fill(ref reader, instance);\r\n" +
                $"        return instance;\r\n";
        }
        else if (usePositionalCtor && positionalCtor is not null)
        {
            deserializeBody = GeneratePositionalDeserializeBody(typeName, isClass, members, positionalCtor, fieldRegistry);
            if (isClass && allMembersSettable)
            {
                fillBody = GenerateAssignmentBody(members, "value", fieldRegistry, isFillContext: true, includeInitOnly: false);
            }
        }
        else if (useObjectInitializerForDeserialize)
        {
            deserializeBody = GenerateObjectInitializerDeserializeBody(typeName, isClass, members, fieldRegistry);
            if (isClass && allMembersSettable)
            {
                fillBody = GenerateAssignmentBody(members, "value", fieldRegistry, isFillContext: true, includeInitOnly: false);
            }
        }
        else
        {
            // Reached by a class with Create() whose members are not all settable: build it with Create(), never default (null).
            string structAssign = GenerateAssignmentBody(members, "instance", fieldRegistry, isFillContext: false, includeInitOnly: false);
            string newInstance = hasStaticCreate ? $"{typeName}.Create()" : "default";
            string defaultReturn = isClass ? "null!" : "default";
            deserializeBody =
                (isClass ? "        if (reader.IsFailed) return null!;\r\n" : string.Empty) +
                $"        if (!FormatterProvider.EnterReadDepth(ref reader)) return {defaultReturn};\r\n" +
                $"        try\r\n" +
                $"        {{\r\n" +
                $"            {typeName} instance = {newInstance};\r\n" +
                IndentLines(structAssign, 4) +
                $"            return instance;\r\n" +
                $"        }}\r\n" +
                $"        finally\r\n" +
                $"        {{\r\n" +
                $"            FormatterProvider.ExitReadDepth();\r\n" +
                $"        }}\r\n";
        }

        string interfaceName = isClass && fillBody is not null ? $"IFillableFormatter<{typeName}>" : $"IFormatter<{typeName}>";

        StringBuilder sb = new(4096);
        _ = sb.AppendLine("// <auto-generated/>");
        _ = sb.AppendLine("using System.Runtime.CompilerServices;");
        _ = sb.AppendLine($"using {KnownNames.CodecMemoryNamespace};");
        _ = sb.AppendLine($"using {KnownNames.LiteSerializerNamespace};");
        _ = sb.AppendLine($"using {KnownNames.CodecExtensionsNamespace};");
        _ = sb.AppendLine();
        _ = sb.AppendLine("#pragma warning disable CS1591");
        _ = sb.AppendLine("#pragma warning disable IDE0240");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();
        _ = sb.AppendLine($"namespace {generatedNamespace}.{KnownNames.FormatterName};");
        _ = sb.AppendLine();
        _ = sb.AppendLine("[System.Diagnostics.StackTraceHidden]");
        _ = sb.AppendLine("[System.Diagnostics.DebuggerStepThrough]");
        _ = sb.AppendLine("[System.Runtime.CompilerServices.SkipLocalsInit]");
        _ = sb.AppendLine($"internal sealed class {formatterClassDeclName} : {interfaceName}{genericConstraints}");
        _ = sb.AppendLine("{");

        if (fieldRegistry.Fields.Count > 0)
        {
            foreach ((string fieldName, string fieldTypeName) in fieldRegistry.Fields)
            {
                _ = sb.AppendLine($"    private static IFormatter<{fieldTypeName}>? {fieldName};");
            }
            _ = sb.AppendLine();
        }

        // ==================== Serialize ====================
        _ = sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]");
        _ = sb.AppendLine($"    public void Serialize(ref DataWriter writer, in {typeName} value)");
        _ = sb.AppendLine("    {");
        if (isClass)
        {
            _ = sb.AppendLine("        System.ArgumentNullException.ThrowIfNull(value);");
            _ = sb.AppendLine();
        }
        if (ImplementsFixedSizeSerializable(symbol))
        {
            _ = sb.AppendLine($"        writer.Expand({typeName}.Size);");
        }
        _ = sb.Append(serializeBody);
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // ==================== Deserialize ====================
        _ = sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]");
        _ = sb.AppendLine($"    public {typeName} Deserialize(ref DataReader reader)");
        _ = sb.AppendLine("    {");
        _ = sb.Append(deserializeBody);
        _ = sb.AppendLine("    }");

        // ==================== Fill ====================
        if (isClass && fillBody is not null)
        {
            _ = sb.AppendLine();
            _ = sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]");
            _ = sb.AppendLine($"    public void Fill(ref DataReader reader, {typeName} value)");
            _ = sb.AppendLine("    {");
            _ = sb.AppendLine("        System.ArgumentNullException.ThrowIfNull(value);");
            _ = sb.AppendLine("        if (!FormatterProvider.EnterReadDepth(ref reader)) return;");
            _ = sb.AppendLine("        try");
            _ = sb.AppendLine("        {");
            _ = sb.Append(IndentLines(fillBody, 4));
            _ = sb.AppendLine("        }");
            _ = sb.AppendLine("        finally");
            _ = sb.AppendLine("        {");
            _ = sb.AppendLine("            FormatterProvider.ExitReadDepth();");
            _ = sb.AppendLine("        }");
            _ = sb.AppendLine("    }");
        }

        _ = sb.AppendLine("}");

        return new SerializeFormatterModel(
            hintName, sb.ToString(), typeName, formatterFullName, formatterClassDeclName,
            isClass, isGeneric, generatedNamespace, null,
            enumList, tupleList, extraCollectionList, dictList, closedGenerics, nullableList);
    }
}
