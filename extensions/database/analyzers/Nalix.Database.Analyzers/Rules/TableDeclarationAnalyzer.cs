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
            DatabaseDiagnosticDescriptors.IndexTargetMemberNotFound);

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

            startContext.RegisterSymbolAction(
                symbolContext => ANALYZE_NAMED_TYPE(
                    symbolContext,
                    tableAttribute,
                    keyAttribute,
                    autoIncAttribute,
                    indexAttribute),
                SymbolKind.NamedType);
        });
    }

    private static void ANALYZE_NAMED_TYPE(
        SymbolAnalysisContext context,
        INamedTypeSymbol tableAttribute,
        INamedTypeSymbol? keyAttribute,
        INamedTypeSymbol? autoIncAttribute,
        INamedTypeSymbol? indexAttribute)
    {
        if (context.Symbol is not INamedTypeSymbol namedType)
        {
            return;
        }

        if (!HAS_ATTRIBUTE(namedType, tableAttribute))
        {
            return;
        }

        Location typeLocation = namedType.Locations.Length > 0 ? namedType.Locations[0] : Location.None;
        if (namedType.TypeKind != TypeKind.Struct || !HAS_PARTIAL_DECLARATION(namedType, context.CancellationToken))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DatabaseDiagnosticDescriptors.TableMustBePartialStruct,
                typeLocation,
                namedType.Name));
            return;
        }

        List<ISymbol> columns = new();
        HashSet<string> columnNames = new(System.StringComparer.Ordinal);
        int keyCount = 0;

        ImmutableArray<ISymbol> members = namedType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (!IS_COLUMN_MEMBER(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

            columns.Add(member);
            _ = columnNames.Add(member.Name);

            bool isKey = keyAttribute is not null && HAS_ATTRIBUTE(member, keyAttribute);
            bool isAutoInc = autoIncAttribute is not null && HAS_ATTRIBUTE(member, autoIncAttribute);
            if (isKey)
            {
                keyCount++;
            }

            bool supportedType = IS_SUPPORTED_COLUMN_TYPE(memberType, out bool isComparable, out bool isAutoIncType);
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

                if (attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is string targetMember)
                {
                    if (!columnNames.Contains(targetMember))
                    {
                        Location attrLocation = attr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
                        context.ReportDiagnostic(Diagnostic.Create(
                            DatabaseDiagnosticDescriptors.IndexTargetMemberNotFound,
                            attrLocation,
                            targetMember,
                            namedType.Name));
                    }
                }
            }
        }
    }

    private static bool IS_COLUMN_MEMBER(ISymbol member, out ITypeSymbol? memberType)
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

    private static bool IS_SUPPORTED_COLUMN_TYPE(ITypeSymbol type, out bool isComparable, out bool isAutoIncType)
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

    private static bool HAS_ATTRIBUTE(ISymbol symbol, INamedTypeSymbol attributeSymbol)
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

    private static bool HAS_PARTIAL_DECLARATION(INamedTypeSymbol namedType, CancellationToken cancellationToken)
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
