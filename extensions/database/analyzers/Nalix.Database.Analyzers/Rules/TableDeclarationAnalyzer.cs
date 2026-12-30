// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Database.Analyzers.Diagnostics;
using Nalix.Database.Analyzers.Internal;

namespace Nalix.Database.Analyzers.Rules;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TableDeclarationAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(
            DatabaseDiagnosticDescriptors.TableMustBePartialStruct,
            DatabaseDiagnosticDescriptors.TableMustHaveSingleKey,
            DatabaseDiagnosticDescriptors.UnsupportedColumnOrKeyType,
            DatabaseDiagnosticDescriptors.InvalidAutoIncrementTarget,
            DatabaseDiagnosticDescriptors.IndexTargetMemberNotFound,
            DatabaseDiagnosticDescriptors.OrderedIndexRequiresComparableColumn,
            DatabaseDiagnosticDescriptors.InvalidForeignKeyTarget,
            DatabaseDiagnosticDescriptors.InvalidDatabaseContextDeclaration,
            DatabaseDiagnosticDescriptors.UninitializedDatabaseTableProperty);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            INamedTypeSymbol? tableAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.TableAttributeMetadataName);
            if (tableAttribute is null)
            {
                return;
            }

            INamedTypeSymbol? keyAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.KeyAttributeMetadataName);
            INamedTypeSymbol? autoIncAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.AutoIncrementAttributeMetadataName);
            INamedTypeSymbol? indexAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.IndexAttributeMetadataName);
            INamedTypeSymbol? foreignKeyAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.ForeignKeyAttributeMetadataName);
            INamedTypeSymbol? dbContextAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.DatabaseContextAttributeMetadataName);
            INamedTypeSymbol? dbContextBase = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.DatabaseContextMetadataName);
            INamedTypeSymbol? dbTableOpen = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.DatabaseTableMetadataName);
            INamedTypeSymbol? guidSymbol = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.GuidMetadataName);
            INamedTypeSymbol? readOnlyMemoryOpen = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.ReadOnlyMemoryMetadataName);
            INamedTypeSymbol? bytes32Symbol = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.Bytes32MetadataName);
            INamedTypeSymbol? blobIdSymbol = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.BlobIdMetadataName);

            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeNamedType(
                    symbolContext,
                    tableAttribute,
                    keyAttribute,
                    autoIncAttribute,
                    indexAttribute,
                    foreignKeyAttribute,
                    dbContextAttribute,
                    dbContextBase,
                    dbTableOpen,
                    guidSymbol,
                    readOnlyMemoryOpen,
                    bytes32Symbol,
                    blobIdSymbol),
                SymbolKind.NamedType);
        });
    }

    private static void AnalyzeNamedType(
        SymbolAnalysisContext context,
        INamedTypeSymbol tableAttribute,
        INamedTypeSymbol? keyAttribute,
        INamedTypeSymbol? autoIncAttribute,
        INamedTypeSymbol? indexAttribute,
        INamedTypeSymbol? foreignKeyAttribute,
        INamedTypeSymbol? dbContextAttribute,
        INamedTypeSymbol? dbContextBase,
        INamedTypeSymbol? dbTableOpen,
        INamedTypeSymbol? guidSymbol,
        INamedTypeSymbol? readOnlyMemoryOpen,
        INamedTypeSymbol? bytes32Symbol,
        INamedTypeSymbol? blobIdSymbol)
    {
        if (context.Symbol is not INamedTypeSymbol namedType)
        {
            return;
        }

        if (dbContextAttribute is not null && HasAttribute(namedType, dbContextAttribute))
        {
            Location ctxLocation = namedType.Locations.Length > 0 ? namedType.Locations[0] : Location.None;
            if (namedType.TypeKind != TypeKind.Class ||
                namedType.IsGenericType ||
                !HasPartialClassDeclaration(namedType, context.CancellationToken) ||
                !InheritsFrom(namedType, dbContextBase))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidDatabaseContextDeclaration,
                    ctxLocation,
                    namedType.Name));
            }
            else if (dbTableOpen is not null)
            {
                AnalyzeContextTableProperties(context, namedType, dbTableOpen);
            }
        }

        if (!HasAttribute(namedType, tableAttribute))
        {
            return;
        }

        Location typeLocation = namedType.Locations.Length > 0 ? namedType.Locations[0] : Location.None;
        if (namedType.TypeKind != TypeKind.Struct || !HasPartialDeclaration(namedType, context.CancellationToken))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DatabaseDiagnosticDescriptors.TableMustBePartialStruct,
                typeLocation,
                namedType.Name));
            return;
        }

        List<ISymbol> columns = new();
        Dictionary<string, (ITypeSymbol Type, bool IsComparable)> columnByName = new(System.StringComparer.Ordinal);
        int keyCount = 0;

        ImmutableArray<ISymbol> members = namedType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (!IsColumnMember(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

            columns.Add(member);

            bool isKey = keyAttribute is not null && HasAttribute(member, keyAttribute);
            bool isAutoInc = autoIncAttribute is not null && HasAttribute(member, autoIncAttribute);
            if (isKey)
            {
                keyCount++;
            }

            bool supportedType = IsSupportedColumnType(
                memberType,
                guidSymbol,
                readOnlyMemoryOpen,
                bytes32Symbol,
                blobIdSymbol,
                out bool isComparable,
                out bool isAutoIncType,
                out bool isNullable);
            columnByName[member.Name] = (memberType, isComparable && !isNullable);

            if (!supportedType || (isKey && (!isComparable || isNullable)))
            {
                Location memberLocation = member.Locations.Length > 0 ? member.Locations[0] : typeLocation;
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.UnsupportedColumnOrKeyType,
                    memberLocation,
                    member.Name,
                    namedType.Name,
                    memberType.ToDisplayString()));
            }

            if (isAutoInc && (!isKey || !isAutoIncType))
            {
                Location memberLocation = member.Locations.Length > 0 ? member.Locations[0] : typeLocation;
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidAutoIncrementTarget,
                    memberLocation,
                    member.Name));
            }

            if (indexAttribute is not null && (!isComparable || isNullable))
            {
                ImmutableArray<AttributeData> memberAttrs = member.GetAttributes();
                for (int j = 0; j < memberAttrs.Length; j++)
                {
                    AttributeData attr = memberAttrs[j];
                    if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, indexAttribute) &&
                        HasOrderedNamedArgument(attr))
                    {
                        Location attrLocation = attr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
                        context.ReportDiagnostic(Diagnostic.Create(
                            DatabaseDiagnosticDescriptors.OrderedIndexRequiresComparableColumn,
                            attrLocation,
                            namedType.Name,
                            member.Name,
                            memberType.ToDisplayString()));
                    }
                }
            }

            if (foreignKeyAttribute is not null && keyAttribute is not null)
            {
                ITypeSymbol fkTargetCompareType = isNullable && memberType is INamedTypeSymbol nullableMember
                    ? nullableMember.TypeArguments[0]
                    : memberType;

                ImmutableArray<AttributeData> memberAttrs = member.GetAttributes();
                for (int j = 0; j < memberAttrs.Length; j++)
                {
                    AttributeData fkAttr = memberAttrs[j];
                    if (!SymbolEqualityComparer.Default.Equals(fkAttr.AttributeClass, foreignKeyAttribute))
                    {
                        continue;
                    }

                    bool validTarget = false;
                    if (fkAttr.ConstructorArguments.Length > 0 &&
                        fkAttr.ConstructorArguments[0].Value is INamedTypeSymbol principalType &&
                        principalType.TypeKind == TypeKind.Struct &&
                        HasAttribute(principalType, tableAttribute) &&
                        TryGetSingleKeyType(principalType, keyAttribute, out ITypeSymbol? principalKeyType) &&
                        SymbolEqualityComparer.Default.Equals(principalKeyType, fkTargetCompareType))
                    {
                        validTarget = true;
                    }

                    if (!validTarget)
                    {
                        Location fkLoc = fkAttr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
                        context.ReportDiagnostic(Diagnostic.Create(
                            DatabaseDiagnosticDescriptors.InvalidForeignKeyTarget,
                            fkLoc,
                            namedType.Name,
                            member.Name,
                            memberType.ToDisplayString()));
                    }
                }
            }
        }

        if (keyAttribute is not null && keyCount != 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DatabaseDiagnosticDescriptors.TableMustHaveSingleKey,
                typeLocation,
                namedType.Name));
        }

        if (indexAttribute is not null)
        {
            ImmutableArray<AttributeData> typeAttrs = namedType.GetAttributes();
            for (int i = 0; i < typeAttrs.Length; i++)
            {
                AttributeData attr = typeAttrs[i];
                if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, indexAttribute))
                {
                    continue;
                }

                bool isOrdered = HasOrderedNamedArgument(attr);
                Location attrLocation = attr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
                for (int c = 0; c < attr.ConstructorArguments.Length; c++)
                {
                    if (attr.ConstructorArguments[c].Value is not string targetMember)
                    {
                        continue;
                    }

                    if (!columnByName.TryGetValue(targetMember, out (ITypeSymbol Type, bool IsComparable) colInfo))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            DatabaseDiagnosticDescriptors.IndexTargetMemberNotFound,
                            attrLocation,
                            targetMember,
                            namedType.Name));
                    }
                    else if (isOrdered && !colInfo.IsComparable)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            DatabaseDiagnosticDescriptors.OrderedIndexRequiresComparableColumn,
                            attrLocation,
                            namedType.Name,
                            targetMember,
                            colInfo.Type.ToDisplayString()));
                    }
                }
            }
        }
    }

    private static bool IsColumnMember(ISymbol member, out ITypeSymbol? memberType)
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

    private static bool IsSupportedColumnType(
        ITypeSymbol type,
        INamedTypeSymbol? guidSymbol,
        INamedTypeSymbol? readOnlyMemoryOpen,
        INamedTypeSymbol? bytes32Symbol,
        INamedTypeSymbol? blobIdSymbol,
        out bool isComparable,
        out bool isAutoIncType,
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
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                isComparable = true;
                isAutoIncType = false;
                return true;

            case SpecialType.System_String:
                isComparable = !isNullable;
                isAutoIncType = false;
                return !isNullable;

            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                isComparable = true;
                isAutoIncType = !isNullable;
                return true;
        }

        if (!isNullable &&
            type is IArrayTypeSymbol arrayType &&
            arrayType.Rank == 1 &&
            arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            isComparable = false;
            isAutoIncType = false;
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
            isComparable = false;
            isAutoIncType = false;
            return true;
        }

        if (guidSymbol is not null && SymbolEqualityComparer.Default.Equals(type, guidSymbol))
        {
            isComparable = true;
            isAutoIncType = false;
            return true;
        }

        if (blobIdSymbol is not null && SymbolEqualityComparer.Default.Equals(type, blobIdSymbol))
        {
            isComparable = true;
            isAutoIncType = false;
            return true;
        }

        if (bytes32Symbol is not null && SymbolEqualityComparer.Default.Equals(type, bytes32Symbol))
        {
            isComparable = false;
            isAutoIncType = false;
            return true;
        }

        isComparable = false;
        isAutoIncType = false;
        return false;
    }

    private static void AnalyzeContextTableProperties(
        SymbolAnalysisContext context,
        INamedTypeSymbol namedType,
        INamedTypeSymbol dbTableOpen)
    {
        List<IMethodSymbol> customCtors = new();
        ImmutableArray<IMethodSymbol> ctors = namedType.InstanceConstructors;
        for (int i = 0; i < ctors.Length; i++)
        {
            IMethodSymbol ctor = ctors[i];
            if (!ctor.IsImplicitlyDeclared && ctor.Parameters.Length >= 1)
            {
                customCtors.Add(ctor);
            }
        }

        if (customCtors.Count == 0)
        {
            return;
        }

        HashSet<string> assignedMembers = new(System.StringComparer.Ordinal);
        for (int i = 0; i < customCtors.Count; i++)
        {
            ImmutableArray<SyntaxReference> ctorRefs = customCtors[i].DeclaringSyntaxReferences;
            for (int r = 0; r < ctorRefs.Length; r++)
            {
                if (ctorRefs[r].GetSyntax(context.CancellationToken) is not ConstructorDeclarationSyntax ctorSyntax)
                {
                    continue;
                }

                SyntaxNode? bodyRoot = (SyntaxNode?)ctorSyntax.Body ?? ctorSyntax.ExpressionBody;
                if (bodyRoot is null)
                {
                    continue;
                }

                foreach (AssignmentExpressionSyntax assignment in bodyRoot.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (assignment.Left is IdentifierNameSyntax id)
                    {
                        _ = assignedMembers.Add(id.Identifier.ValueText);
                    }
                    else if (assignment.Left is MemberAccessExpressionSyntax ma &&
                             ma.Expression is ThisExpressionSyntax)
                    {
                        _ = assignedMembers.Add(ma.Name.Identifier.ValueText);
                    }
                }
            }
        }

        ImmutableArray<ISymbol> members = namedType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i] is not IPropertySymbol prop ||
                prop.DeclaredAccessibility != Accessibility.Public ||
                prop.IsStatic ||
                prop.IsIndexer ||
                prop.SetMethod is not null)
            {
                continue;
            }

            if (prop.Type is not INamedTypeSymbol propType ||
                !propType.IsGenericType ||
                propType.TypeArguments.Length != 2 ||
                !SymbolEqualityComparer.Default.Equals(propType.OriginalDefinition, dbTableOpen))
            {
                continue;
            }

            bool isGetterOnlyAuto = false;
            ImmutableArray<SyntaxReference> propRefs = prop.DeclaringSyntaxReferences;
            for (int r = 0; r < propRefs.Length; r++)
            {
                if (propRefs[r].GetSyntax(context.CancellationToken) is PropertyDeclarationSyntax propSyntax &&
                    propSyntax.ExpressionBody is null &&
                    propSyntax.Initializer is null &&
                    propSyntax.AccessorList is { } accessors)
                {
                    for (int a = 0; a < accessors.Accessors.Count; a++)
                    {
                        AccessorDeclarationSyntax acc = accessors.Accessors[a];
                        if (acc.IsKind(SyntaxKind.GetAccessorDeclaration) &&
                            acc.Body is null &&
                            acc.ExpressionBody is null)
                        {
                            isGetterOnlyAuto = true;
                            break;
                        }
                    }
                }
            }

            if (isGetterOnlyAuto && !assignedMembers.Contains(prop.Name))
            {
                Location propLocation = prop.Locations.Length > 0 ? prop.Locations[0] : Location.None;
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.UninitializedDatabaseTableProperty,
                    propLocation,
                    prop.Name,
                    namedType.Name));
            }
        }
    }

    private static bool HasOrderedNamedArgument(AttributeData attr)
    {
        for (int i = 0; i < attr.NamedArguments.Length; i++)
        {
            if (attr.NamedArguments[i].Key == DatabaseKnownNames.ArgIsOrdered &&
                attr.NamedArguments[i].Value.Value is bool ordered)
            {
                return ordered;
            }
        }

        return false;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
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

    private static bool TryGetSingleKeyType(
        INamedTypeSymbol principalType,
        INamedTypeSymbol keyAttribute,
        out ITypeSymbol? keyType)
    {
        keyType = null;
        int count = 0;
        ImmutableArray<ISymbol> members = principalType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (!IsColumnMember(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

            if (HasAttribute(member, keyAttribute))
            {
                keyType = memberType;
                count++;
            }
        }

        return count == 1 && keyType is not null;
    }

    private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol? baseType)
    {
        if (baseType is null)
        {
            return false;
        }

        INamedTypeSymbol? current = type.BaseType;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static bool HasPartialClassDeclaration(INamedTypeSymbol namedType, CancellationToken cancellationToken)
    {
        ImmutableArray<SyntaxReference> references = namedType.DeclaringSyntaxReferences;
        for (int i = 0; i < references.Length; i++)
        {
            if (references[i].GetSyntax(cancellationToken) is ClassDeclarationSyntax classSyntax &&
                classSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPartialDeclaration(INamedTypeSymbol namedType, CancellationToken cancellationToken)
    {
        ImmutableArray<SyntaxReference> references = namedType.DeclaringSyntaxReferences;
        for (int i = 0; i < references.Length; i++)
        {
            if (references[i].GetSyntax(cancellationToken) is StructDeclarationSyntax structSyntax &&
                structSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }
}
