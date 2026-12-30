// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Collections.Immutable;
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
            DatabaseDiagnosticDescriptors.InvalidDatabaseContextDeclaration);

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

            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeNamedType(
                    symbolContext,
                    tableAttribute,
                    keyAttribute,
                    autoIncAttribute,
                    indexAttribute,
                    foreignKeyAttribute,
                    dbContextAttribute,
                    dbContextBase),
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
        INamedTypeSymbol? dbContextBase)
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

            bool supportedType = IsSupportedColumnType(memberType, out bool isComparable, out bool isAutoIncType);
            columnByName[member.Name] = (memberType, isComparable);

            if (!supportedType || (isKey && !isComparable))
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

            if (indexAttribute is not null && !isComparable)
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
                        SymbolEqualityComparer.Default.Equals(principalKeyType, memberType))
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

    private static bool IsSupportedColumnType(ITypeSymbol type, out bool isComparable, out bool isAutoIncType)
    {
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
            case SpecialType.System_String:
                isComparable = true;
                isAutoIncType = false;
                return true;

            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                isComparable = true;
                isAutoIncType = true;
                return true;
        }

        if (type is IArrayTypeSymbol arrayType &&
            arrayType.Rank == 1 &&
            arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            isComparable = false;
            isAutoIncType = false;
            return true;
        }

        if (type is INamedTypeSymbol romType &&
            romType.IsGenericType &&
            romType.TypeArguments.Length == 1 &&
            romType.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            romType.OriginalDefinition.ToDisplayString() == "System.ReadOnlyMemory<T>")
        {
            isComparable = false;
            isAutoIncType = false;
            return true;
        }

        if (type.ToDisplayString() == "System.Guid")
        {
            isComparable = true;
            isAutoIncType = false;
            return true;
        }

        isComparable = false;
        isAutoIncType = false;
        return false;
    }

    private static bool HasOrderedNamedArgument(AttributeData attr)
    {
        for (int i = 0; i < attr.NamedArguments.Length; i++)
        {
            if (attr.NamedArguments[i].Key == "IsOrdered" &&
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
