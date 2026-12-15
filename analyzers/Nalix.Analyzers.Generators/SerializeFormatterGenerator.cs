// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Generators.Internal;

#pragma warning disable IDE0072 // Add missing cases

namespace Nalix.Analyzers.Generators;

/// <inheritdoc/>
[Generator]
public sealed class SerializeFormatterGenerator : IIncrementalGenerator
{
    public readonly struct ClosedGenericRegistration : IEquatable<ClosedGenericRegistration>
    {
        public string FullTypeName { get; }
        public string FormatterConstructionExpr { get; }
        public bool IsClass { get; }

        public ClosedGenericRegistration(string fullTypeName, string formatterConstructionExpr, bool isClass)
        {
            this.FullTypeName = fullTypeName;
            this.FormatterConstructionExpr = formatterConstructionExpr;
            this.IsClass = isClass;
        }

        public bool Equals(ClosedGenericRegistration other)
            => this.FullTypeName == other.FullTypeName &&
               this.FormatterConstructionExpr == other.FormatterConstructionExpr &&
               this.IsClass == other.IsClass;

        public override bool Equals(object obj) => obj is ClosedGenericRegistration other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.FullTypeName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.FormatterConstructionExpr?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsClass.GetHashCode();
                return hash;
            }
        }
    }

    public readonly struct SerializeFormatterModel : IEquatable<SerializeFormatterModel>
    {
        public string HintName { get; }
        public string SourceCode { get; }
        public string FullTypeName { get; }
        public string FormatterFullName { get; }
        public string FormatterName { get; }
        public bool IsClass { get; }
        public bool IsGeneric { get; }
        public string? GeneratedNamespace { get; }
        public Diagnostic? Diagnostic { get; }
        public ImmutableArray<string> EnumTypes { get; }
        public ImmutableArray<string> TupleArgs { get; }
        public ImmutableArray<string> ExtraCollectionElementTypes { get; }
        public ImmutableArray<string> DictionaryTypes { get; }
        public ImmutableArray<ClosedGenericRegistration> ClosedGenerics { get; }
        public ImmutableArray<string> NullableValueTypes { get; }

        public SerializeFormatterModel(
            string hintName,
            string sourceCode,
            string fullTypeName,
            string formatterFullName,
            string formatterName,
            bool isClass,
            bool isGeneric,
            string? generatedNamespace,
            Diagnostic? diagnostic,
            ImmutableArray<string> enumTypes,
            ImmutableArray<string> tupleArgs,
            ImmutableArray<string> extraCollectionElementTypes,
            ImmutableArray<string> dictionaryTypes,
            ImmutableArray<ClosedGenericRegistration> closedGenerics,
            ImmutableArray<string> nullableValueTypes)
        {
            this.HintName = hintName;
            this.SourceCode = sourceCode;
            this.FullTypeName = fullTypeName;
            this.FormatterFullName = formatterFullName;
            this.FormatterName = formatterName;
            this.IsClass = isClass;
            this.IsGeneric = isGeneric;
            this.GeneratedNamespace = generatedNamespace;
            this.Diagnostic = diagnostic;
            this.EnumTypes = enumTypes;
            this.TupleArgs = tupleArgs;
            this.ExtraCollectionElementTypes = extraCollectionElementTypes;
            this.DictionaryTypes = dictionaryTypes;
            this.ClosedGenerics = closedGenerics;
            this.NullableValueTypes = nullableValueTypes;
        }

        public bool Equals(SerializeFormatterModel other)
        {
            if (this.HintName != other.HintName ||
                this.SourceCode != other.SourceCode ||
                this.FullTypeName != other.FullTypeName ||
                this.FormatterFullName != other.FormatterFullName ||
                this.FormatterName != other.FormatterName ||
                this.IsClass != other.IsClass ||
                this.IsGeneric != other.IsGeneric ||
                this.GeneratedNamespace != other.GeneratedNamespace)
            {
                return false;
            }

            if (this.Diagnostic == null && other.Diagnostic != null)
            {
                return false;
            }

            if (this.Diagnostic != null && other.Diagnostic == null)
            {
                return false;
            }

            if (this.Diagnostic != null && other.Diagnostic != null && !this.Diagnostic.Equals(other.Diagnostic))
            {
                return false;
            }

            // NB: EnumTypes/TupleArgs may be default (uninitialized) when this model came from a
            // `return default` path. Accessing a default ImmutableArray throws NRE, which the
            // incremental generator surfaces as an IDE-wide crash. Compare through the null-safe helper.
            return Internal.ModelEquality.SequenceEqual(this.EnumTypes, other.EnumTypes)
                && Internal.ModelEquality.SequenceEqual(this.TupleArgs, other.TupleArgs)
                && Internal.ModelEquality.SequenceEqual(this.ExtraCollectionElementTypes, other.ExtraCollectionElementTypes)
                && Internal.ModelEquality.SequenceEqual(this.DictionaryTypes, other.DictionaryTypes)
                && Internal.ModelEquality.SequenceEqual(this.ClosedGenerics, other.ClosedGenerics)
                && Internal.ModelEquality.SequenceEqual(this.NullableValueTypes, other.NullableValueTypes);
        }

        public override bool Equals(object obj) => obj is SerializeFormatterModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.HintName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.FullTypeName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.FormatterFullName?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsClass.GetHashCode();
                hash = (hash * 23) + this.IsGeneric.GetHashCode();
                return hash;
            }
        }
    }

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
    /// Recursively collects all enum types, ValueTuples containing enums or complex/nested types,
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
                // A tuple member that is not all-unmanaged (a string item, for example) is written
                // through FormatterProvider, so it needs a registered tuple formatter even when it
                // holds no enum or complex type. FormatterProvider only pre-builds a few shapes.
                if (named.TypeArguments.Length <= 5 &&
                    !ContainsTypeParameter(named) &&
                    (named.TypeArguments.Any(ContainsEnumType) ||
                     named.TypeArguments.Any(ContainsComplexOrNestedType) ||
                     !named.IsUnmanagedType))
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
    /// elsewhere (a <c>[GenerateFormatter]</c> struct or a non-unmanaged tuple), but whose nullable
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

        // An all-unmanaged tuple has no registered tuple formatter to wrap, so leave it alone.
        return underlying is INamedTypeSymbol { IsTupleType: true } tuple &&
               tuple.TypeArguments.Length <= 5 &&
               !tuple.IsUnmanagedType;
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

        if (type is INamedTypeSymbol named && !named.TypeArguments.IsDefaultOrEmpty)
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

    /// <summary>
    /// Returns true if the type contains an enum type at any nesting level.
    /// </summary>
    private static bool ContainsEnumType(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        if (type is INamedTypeSymbol namedNullable && namedNullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && namedNullable.TypeArguments.Length == 1)
        {
            return ContainsEnumType(namedNullable.TypeArguments[0]);
        }

        if (type is IArrayTypeSymbol arrayType)
        {
            return ContainsEnumType(arrayType.ElementType);
        }

        if (type is INamedTypeSymbol named && !named.TypeArguments.IsDefaultOrEmpty)
        {
            foreach (ITypeSymbol arg in named.TypeArguments)
            {
                if (ContainsEnumType(arg))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ContainsComplexOrNestedType(ITypeSymbol type)
    {
        if (HasGenerateFormatterAttribute(type))
        {
            return true;
        }

        if (type is IArrayTypeSymbol)
        {
            return true;
        }

        if (type is INamedTypeSymbol named && !named.TypeArguments.IsDefaultOrEmpty)
        {
            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                return ContainsComplexOrNestedType(named.TypeArguments[0]);
            }

            return true;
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
                string args = string.Join(", ", dto.TypeArguments.Select(static a => a.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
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

    private static string GenerateObjectInitializerDeserializeBody(
        string typeName,
        bool isClass,
        List<ISymbol> members,
        FormatterFieldRegistry fieldRegistry)
    {
        StringBuilder sb = new();
        if (isClass)
        {
            _ = sb.AppendLine("        if (reader.IsFailed) return null!;");
        }
        _ = sb.AppendLine($"        if (!FormatterProvider.EnterReadDepth(ref reader)) return {(isClass ? "null!" : "default")};");
        _ = sb.AppendLine("        try");
        _ = sb.AppendLine("        {");

        List<(ISymbol Member, string LocalName)> readLocals = new(members.Count);
        for (int i = 0; i < members.Count; i++)
        {
            ISymbol m = members[i];
            if (!IsReadableForAssignment(m, includeInitOnly: true))
            {
                // Serialize writes this member; consume its bytes so the members after it stay in sync.
                _ = sb.AppendLine($"            _ = {GenerateReadExpression(GetSymbolType(m), fieldRegistry)};");
                continue;
            }

            string localName = $"_m{i}_{m.Name}";
            string readExpr = GenerateReadExpression(GetSymbolType(m), fieldRegistry);
            _ = sb.AppendLine($"            {GetTypeName(GetSymbolType(m))} {localName} = {readExpr};");
            readLocals.Add((m, localName));
        }

        _ = sb.AppendLine($"            return new {typeName}");
        _ = sb.AppendLine("            {");
        foreach ((ISymbol m, string localName) in readLocals)
        {
            _ = sb.AppendLine($"                {SerializationMember.AccessName(m)} = {localName},");
        }
        _ = sb.AppendLine("            };");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        finally");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            FormatterProvider.ExitReadDepth();");
        _ = sb.AppendLine("        }");
        return sb.ToString();
    }

    private static string GeneratePositionalDeserializeBody(
        string typeName,
        bool isClass,
        List<ISymbol> members,
        IMethodSymbol ctor,
        FormatterFieldRegistry fieldRegistry)
    {
        StringBuilder sb = new();
        if (isClass)
        {
            _ = sb.AppendLine("        if (reader.IsFailed) return null!;");
        }
        _ = sb.AppendLine($"        if (!FormatterProvider.EnterReadDepth(ref reader)) return {(isClass ? "null!" : "default")};");
        _ = sb.AppendLine("        try");
        _ = sb.AppendLine("        {");

        Dictionary<string, string> memberValuesByName = new(StringComparer.OrdinalIgnoreCase);
        List<(ISymbol Member, string LocalName)> extraInitMembers = [];

        for (int i = 0; i < members.Count; i++)
        {
            ISymbol m = members[i];
            string localName = $"_m{i}_{m.Name}";
            string readExpr = GenerateReadExpression(GetSymbolType(m), fieldRegistry);
            _ = sb.AppendLine($"            {GetTypeName(GetSymbolType(m))} {localName} = {readExpr};");
            memberValuesByName[m.Name] = localName;

            bool isCtorParam = ctor.Parameters.Any(p => string.Equals(p.Name, m.Name, StringComparison.OrdinalIgnoreCase));
            if (!isCtorParam && IsReadableForAssignment(m, includeInitOnly: true))
            {
                extraInitMembers.Add((m, localName));
            }
        }

        string ctorArgs = string.Join(", ", ctor.Parameters.Select(p =>
            memberValuesByName.TryGetValue(p.Name, out string? local) ? local : "default!"));

        if (extraInitMembers.Count == 0)
        {
            _ = sb.AppendLine($"            return new {typeName}({ctorArgs});");
        }
        else
        {
            _ = sb.AppendLine($"            return new {typeName}({ctorArgs})");
            _ = sb.AppendLine("            {");
            foreach ((ISymbol m, string localName) in extraInitMembers)
            {
                _ = sb.AppendLine($"                {SerializationMember.AccessName(m)} = {localName},");
            }
            _ = sb.AppendLine("            };");
        }

        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        finally");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            FormatterProvider.ExitReadDepth();");
        _ = sb.AppendLine("        }");
        return sb.ToString();
    }

    private static string IndentLines(string text, int spaces)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string pad = new(' ', spaces);
        StringBuilder sb = new(text.Length + 64);
        string[] lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (i == lines.Length - 1 && line.Length == 0)
            {
                continue;
            }
            if (line.Length > 0)
            {
                _ = sb.Append(pad);
            }
            _ = sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static bool IsInitOnlyOrRequired(ISymbol member) =>
        member is IPropertySymbol prop &&
        (prop.IsRequired || (prop.SetMethod is { IsInitOnly: true }));

    private static bool IsReadableForAssignment(ISymbol member, bool includeInitOnly)
    {
        if (member is IFieldSymbol field)
        {
            return !field.IsReadOnly && !field.IsConst;
        }

        if (member is IPropertySymbol prop)
        {
            if (prop.SetMethod is null)
            {
                return false;
            }

            if (prop.SetMethod.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                return false;
            }

            return includeInitOnly || !prop.SetMethod.IsInitOnly;
        }

        return false;
    }

    private static bool HasAccessibleParameterlessConstructor(INamedTypeSymbol symbol)
    {
        if (!symbol.IsReferenceType)
        {
            // Structs always have an implicit default value/parameterless constructor unless explicitly inaccessible.
            return true;
        }

        return symbol.InstanceConstructors.Any(static c =>
            c.Parameters.Length == 0 &&
            c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);
    }

    private static IMethodSymbol? FindMatchingPositionalConstructor(INamedTypeSymbol symbol, List<ISymbol> members)
    {
        HashSet<string> memberNames = new(members.Select(static m => m.Name), StringComparer.OrdinalIgnoreCase);

        IMethodSymbol? best = null;
        foreach (IMethodSymbol ctor in symbol.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) ||
                ctor.Parameters.Length == 0)
            {
                continue;
            }

            // Skip copy constructor on records: single parameter of the record's own type.
            if (symbol.IsRecord && ctor.Parameters.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, symbol))
            {
                continue;
            }

            if (ctor.Parameters.All(p => memberNames.Contains(p.Name)))
            {
                if (best is null || ctor.Parameters.Length > best.Parameters.Length)
                {
                    best = ctor;
                }
            }
        }

        return best;
    }

    private static bool HasStaticCreateMethod(ITypeSymbol type)
    {
        ITypeSymbol? current = type;
        while (current is not null && current.SpecialType == SpecialType.None)
        {
            bool hasCreate = current.GetMembers()
                .OfType<IMethodSymbol>()
                .Any(m => m is { Name: "Create", IsStatic: true, Parameters.Length: 0, DeclaredAccessibility: Accessibility.Public or Accessibility.Internal });
            if (hasCreate)
            {
                return true;
            }

            current = current.BaseType;
        }
        return false;
    }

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
        string generatedNamespace = null!;

        foreach (SerializeFormatterModel m in targets)
        {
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
        => $"<{string.Join(", ", symbol.TypeParameters.Select(static tp => tp.Name))}>";

    private static string GetTypeParameterConstraints(INamedTypeSymbol symbol)
    {
        StringBuilder sb = new();
        foreach (ITypeParameterSymbol tp in symbol.TypeParameters)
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
        Stack<string> names = new();
        ITypeSymbol? current = type;
        while (current is not null)
        {
            names.Push(current.MetadataName.Replace('`', '_').Replace('.', '_').Replace('+', '_'));
            current = current.ContainingType;
        }

        string nsPrefix = type.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString().Replace('.', '_') + "_"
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
