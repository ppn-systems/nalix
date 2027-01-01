// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Database.Analyzers.Diagnostics;
using Nalix.Database.Analyzers.Internal;

namespace Nalix.Database.Analyzers.Rules;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed partial class TableDeclarationAnalyzer : DiagnosticAnalyzer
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
            DatabaseDiagnosticDescriptors.UninitializedDatabaseTableProperty,
            DatabaseDiagnosticDescriptors.InvalidColumnDeclarationOrDefault,
            DatabaseDiagnosticDescriptors.InvalidIndexDeclaration,
            DatabaseDiagnosticDescriptors.ReservedTableMemberName);

    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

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
            INamedTypeSymbol? colDefaultAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.ColumnDefaultAttributeMetadataName);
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
                    colDefaultAttribute,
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
        INamedTypeSymbol? colDefaultAttribute,
        INamedTypeSymbol? dbContextAttribute,
        INamedTypeSymbol? dbContextBase,
        INamedTypeSymbol? dbTableOpen,
        INamedTypeSymbol? guidSymbol,
        INamedTypeSymbol? readOnlyMemoryOpen,
        INamedTypeSymbol? bytes32Symbol,
        INamedTypeSymbol? blobIdSymbol)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        if (context.Symbol is not INamedTypeSymbol namedType)
        {
            return;
        }

        if (dbContextAttribute is not null && HasAttribute(namedType, dbContextAttribute))
        {
            Location ctxLocation = namedType.Locations.Length > 0 ? namedType.Locations[0] : Location.None;
            if (namedType.TypeKind != TypeKind.Class ||
                namedType.IsAbstract ||
                namedType.IsGenericType ||
                namedType.ContainingType is not null ||
                !HasPartialDeclaration<ClassDeclarationSyntax>(namedType, context.CancellationToken) ||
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
        if (namedType.TypeKind != TypeKind.Struct ||
            namedType.IsReadOnly ||
            namedType.IsRefLikeType ||
            namedType.IsGenericType ||
            namedType.ContainingType is not null ||
            (namedType.DeclaredAccessibility != Accessibility.Public &&
             namedType.DeclaredAccessibility != Accessibility.Internal) ||
            !HasPartialDeclaration<StructDeclarationSyntax>(namedType, context.CancellationToken))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DatabaseDiagnosticDescriptors.TableMustBePartialStruct,
                typeLocation,
                namedType.Name));
            return;
        }

        ReportReservedMemberNames(context, namedType, typeLocation);

        string tableName = ExtractTableName(namedType, tableAttribute);
        Dictionary<string, (ITypeSymbol Type, bool IsComparable)> columnByName = new(StringComparer.Ordinal);
        HashSet<string> indexNames = new(StringComparer.Ordinal);
        int keyCount = 0;

        ImmutableArray<ISymbol> members = namedType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (CheckInvalidColumnDeclaration(
                context,
                namedType,
                member,
                typeLocation,
                keyAttribute,
                autoIncAttribute,
                indexAttribute,
                foreignKeyAttribute,
                colDefaultAttribute))
            {
                continue;
            }

            if (!IsColumnMember(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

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

            if (colDefaultAttribute is not null)
            {
                ValidateMemberColumnDefault(context, namedType, member, memberType, isNullable, colDefaultAttribute, typeLocation);
            }

            if (indexAttribute is not null)
            {
                AnalyzeMemberIndexes(
                    context,
                    namedType,
                    tableName,
                    member,
                    memberType,
                    isComparable && !isNullable,
                    indexAttribute,
                    indexNames,
                    typeLocation);
            }

            if (foreignKeyAttribute is not null && keyAttribute is not null)
            {
                AnalyzeMemberForeignKeys(
                    context,
                    namedType,
                    member,
                    memberType,
                    isNullable,
                    tableAttribute,
                    keyAttribute,
                    foreignKeyAttribute,
                    typeLocation);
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
            AnalyzeTypeIndexes(context, namedType, tableName, indexAttribute, columnByName, indexNames, typeLocation);
        }
    }
}
