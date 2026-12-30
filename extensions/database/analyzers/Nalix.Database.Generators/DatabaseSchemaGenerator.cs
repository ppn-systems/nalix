// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nalix.Database.Generators.Internal;

namespace Nalix.Database.Generators;

[Generator(LanguageNames.CSharp)]
public sealed partial class DatabaseSchemaGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<TableDeclarationModel> tables = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorKnownNames.TableAttributeMetadataName,
                predicate: static (node, _) => node is StructDeclarationSyntax structSyntax &&
                                               structSyntax.Modifiers.Any(SyntaxKind.PartialKeyword),
                transform: static (ctx, _) => ExtractModel(ctx))
            .Where(static model => !string.IsNullOrEmpty(model.TypeName));

        context.RegisterSourceOutput(tables, static (spc, model) => EmitTable(spc, model));
    }

    private static TableDeclarationModel ExtractModel(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind != TypeKind.Struct ||
            symbol.ContainingType is not null ||
            symbol.IsGenericType)
        {
            return default;
        }

        Compilation compilation = context.SemanticModel.Compilation;
        INamedTypeSymbol? keyAttr = compilation.GetTypeByMetadataName(GeneratorKnownNames.KeyAttributeMetadataName);
        INamedTypeSymbol? indexAttr = compilation.GetTypeByMetadataName(GeneratorKnownNames.IndexAttributeMetadataName);
        INamedTypeSymbol? autoIncAttr = compilation.GetTypeByMetadataName(GeneratorKnownNames.AutoIncrementAttributeMetadataName);
        INamedTypeSymbol? tableAttrSym = compilation.GetTypeByMetadataName(GeneratorKnownNames.TableAttributeMetadataName);
        INamedTypeSymbol? foreignKeyAttr = compilation.GetTypeByMetadataName(GeneratorKnownNames.ForeignKeyAttributeMetadataName);
        INamedTypeSymbol? colDefaultAttr = compilation.GetTypeByMetadataName(GeneratorKnownNames.ColumnDefaultAttributeMetadataName);
        if (keyAttr is null)
        {
            return default;
        }

        INamedTypeSymbol? guidSymbol = compilation.GetTypeByMetadataName(GeneratorKnownNames.GuidMetadataName);
        INamedTypeSymbol? readOnlyMemoryOpen = compilation.GetTypeByMetadataName(GeneratorKnownNames.ReadOnlyMemoryMetadataName);
        INamedTypeSymbol? bytes32Symbol = compilation.GetTypeByMetadataName(GeneratorKnownNames.Bytes32MetadataName);
        INamedTypeSymbol? blobIdSymbol = compilation.GetTypeByMetadataName(GeneratorKnownNames.BlobIdMetadataName);

        string ns = symbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : symbol.ContainingNamespace.ToDisplayString();

        string accessibility = symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(accessibility))
        {
            return default;
        }

        string tableName = symbol.Name;
        bool isEphemeral = false;
        byte evictionPolicyByte = 0;

        ImmutableArray<AttributeData> attrs = context.Attributes;
        if (!attrs.IsDefaultOrEmpty)
        {
            AttributeData tableAttr = attrs[0];
            if (tableAttr.ConstructorArguments.Length > 0 &&
                tableAttr.ConstructorArguments[0].Value is string ctorName &&
                !string.IsNullOrWhiteSpace(ctorName))
            {
                tableName = ctorName;
            }

            ImmutableArray<KeyValuePair<string, TypedConstant>> namedArgs = tableAttr.NamedArguments;
            for (int i = 0; i < namedArgs.Length; i++)
            {
                KeyValuePair<string, TypedConstant> arg = namedArgs[i];
                if (arg.Key == GeneratorKnownNames.ArgName && arg.Value.Value is string explicitName && !string.IsNullOrWhiteSpace(explicitName))
                {
                    tableName = explicitName;
                }
                else if (arg.Key == GeneratorKnownNames.ArgIsEphemeral && arg.Value.Value is bool eph)
                {
                    isEphemeral = eph;
                }
                else if (arg.Key == GeneratorKnownNames.ArgEvictionPolicy && arg.Value.Value is byte ep)
                {
                    evictionPolicyByte = ep;
                }
            }
        }

        if (isEphemeral)
        {
            evictionPolicyByte = 0;
        }

        ImmutableArray<ColumnModel>.Builder columnsBuilder = ImmutableArray.CreateBuilder<ColumnModel>();
        Dictionary<string, ushort> columnOrdinalByName = new(StringComparer.Ordinal);
        HashSet<string> usedMemberNames = new(StringComparer.Ordinal);
        ImmutableArray<IndexModel>.Builder indexesBuilder = ImmutableArray.CreateBuilder<IndexModel>();
        ImmutableArray<ForeignKeyModel>.Builder fkBuilder = ImmutableArray.CreateBuilder<ForeignKeyModel>();

        int keyColumnOrdinal = -1;
        int keyCount = 0;

        ImmutableArray<ISymbol> members = symbol.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            _ = usedMemberNames.Add(members[i].Name);
        }

        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (!SchemaModelHelpers.TryGetColumnMember(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

            if (!SchemaModelHelpers.TryMapColumnKind(
                memberType,
                guidSymbol,
                readOnlyMemoryOpen,
                bytes32Symbol,
                blobIdSymbol,
                out ColumnKind kind,
                out int fixedSize,
                out string typeDisplay,
                out bool isComparable,
                out bool isNullable))
            {
                return default;
            }

            bool isKey = SchemaModelHelpers.HasAttribute(member, keyAttr);
            if (isKey)
            {
                if (!isComparable || isNullable)
                {
                    return default;
                }

                keyColumnOrdinal = columnsBuilder.Count;
                keyCount++;
            }

            bool isAutoInc = autoIncAttr is not null && SchemaModelHelpers.HasAttribute(member, autoIncAttr);
            if (isAutoInc && isNullable)
            {
                return default;
            }

            string defaultLiteral = colDefaultAttr is not null
                ? SchemaModelHelpers.ExtractDefaultLiteral(member, colDefaultAttr, kind)
                : string.Empty;
            ushort ordinal = (ushort)columnsBuilder.Count;
            columnsBuilder.Add(new ColumnModel(
                ordinal,
                member.Name,
                typeDisplay,
                kind,
                fixedSize,
                isKey,
                isAutoInc,
                isComparable,
                isNullable,
                defaultLiteral));
            columnOrdinalByName[member.Name] = ordinal;

            if (foreignKeyAttr is not null && tableAttrSym is not null)
            {
                ImmutableArray<AttributeData> memberFkAttrs = member.GetAttributes();
                for (int j = 0; j < memberFkAttrs.Length; j++)
                {
                    AttributeData fkAttr = memberFkAttrs[j];
                    if (!SymbolEqualityComparer.Default.Equals(fkAttr.AttributeClass, foreignKeyAttr))
                    {
                        continue;
                    }

                    if (TryExtractForeignKey(
                        ordinal,
                        member.Name,
                        memberType,
                        isNullable,
                        fkAttr,
                        tableAttrSym,
                        keyAttr,
                        guidSymbol,
                        readOnlyMemoryOpen,
                        bytes32Symbol,
                        blobIdSymbol,
                        out ForeignKeyModel fkModel))
                    {
                        fkBuilder.Add(fkModel);
                    }
                }
            }

            if (indexAttr is not null)
            {
                ImmutableArray<AttributeData> memberAttrs = member.GetAttributes();
                for (int j = 0; j < memberAttrs.Length; j++)
                {
                    AttributeData idxAttr = memberAttrs[j];
                    if (!SymbolEqualityComparer.Default.Equals(idxAttr.AttributeClass, indexAttr))
                    {
                        continue;
                    }

                    IndexModel? indexModel = BuildIndexModel(
                        tableName,
                        ImmutableArray.Create(member.Name),
                        ImmutableArray.Create(ordinal),
                        isComparable && !isNullable,
                        (ushort)indexesBuilder.Count,
                        usedMemberNames,
                        idxAttr);
                    if (indexModel is null)
                    {
                        return default;
                    }

                    indexesBuilder.Add(indexModel.Value);
                }
            }
        }

        if (keyCount != 1 || keyColumnOrdinal < 0)
        {
            return default;
        }

        if (indexAttr is not null)
        {
            ImmutableArray<ColumnModel> currentCols = columnsBuilder.ToImmutable();
            ImmutableArray<AttributeData> typeAttrs = symbol.GetAttributes();
            for (int i = 0; i < typeAttrs.Length; i++)
            {
                AttributeData idxAttr = typeAttrs[i];
                if (!SymbolEqualityComparer.Default.Equals(idxAttr.AttributeClass, indexAttr) ||
                    idxAttr.ConstructorArguments.Length == 0)
                {
                    continue;
                }

                ImmutableArray<string>.Builder colNames = ImmutableArray.CreateBuilder<string>(idxAttr.ConstructorArguments.Length);
                ImmutableArray<ushort>.Builder colOrdinals = ImmutableArray.CreateBuilder<ushort>(idxAttr.ConstructorArguments.Length);
                bool allComparable = true;

                for (int c = 0; c < idxAttr.ConstructorArguments.Length; c++)
                {
                    if (idxAttr.ConstructorArguments[c].Value is not string targetMember ||
                        !columnOrdinalByName.TryGetValue(targetMember, out ushort colOrdinal))
                    {
                        return default;
                    }

                    colNames.Add(targetMember);
                    colOrdinals.Add(colOrdinal);
                    if (currentCols[colOrdinal].IsNullable || !currentCols[colOrdinal].IsComparable)
                    {
                        allComparable = false;
                    }
                }

                IndexModel? indexModel = BuildIndexModel(
                    tableName,
                    colNames.ToImmutable(),
                    colOrdinals.ToImmutable(),
                    allComparable,
                    (ushort)indexesBuilder.Count,
                    usedMemberNames,
                    idxAttr);
                if (indexModel is null)
                {
                    return default;
                }

                indexesBuilder.Add(indexModel.Value);
            }
        }

        ImmutableArray<IndexModel> finalIndexes = indexesBuilder.ToImmutable();
        for (int i = 0; i < fkBuilder.Count; i++)
        {
            ForeignKeyModel fk = fkBuilder[i];
            int depIdx = -1;
            for (int j = 0; j < finalIndexes.Length; j++)
            {
                if (finalIndexes[j].ColumnOrdinals.Length == 1 &&
                    finalIndexes[j].ColumnOrdinals[0] == fk.ColumnOrdinal)
                {
                    depIdx = j;
                    break;
                }
            }

            fkBuilder[i] = new ForeignKeyModel(
                fk.ColumnOrdinal,
                fk.ColumnName,
                fk.PrincipalTypeFullName,
                fk.PrincipalTableName,
                fk.PrincipalTableId,
                fk.PrincipalKeyTypeDisplay,
                fk.OnDeleteByte,
                fk.IsOptional,
                fk.IsNullableColumn,
                depIdx);
        }

        return new TableDeclarationModel(
            ns,
            symbol.Name,
            accessibility,
            tableName,
            SchemaModelHelpers.Fnv1a32(tableName),
            isEphemeral,
            evictionPolicyByte,
            keyColumnOrdinal,
            columnsBuilder.ToImmutable(),
            finalIndexes,
            fkBuilder.ToImmutable());
    }

    private static IndexModel? BuildIndexModel(
        string tableName,
        ImmutableArray<string> columnNames,
        ImmutableArray<ushort> columnOrdinals,
        bool allComparable,
        ushort indexOrdinal,
        HashSet<string> usedMemberNames,
        AttributeData idxAttr)
    {
        string idxName = $"{tableName}_{string.Join("_", columnNames)}_idx";
        bool isUnique = false;
        bool isOrdered = false;
        for (int k = 0; k < idxAttr.NamedArguments.Length; k++)
        {
            if (idxAttr.NamedArguments[k].Key == GeneratorKnownNames.ArgName &&
                idxAttr.NamedArguments[k].Value.Value is string n &&
                !string.IsNullOrWhiteSpace(n))
            {
                idxName = n;
            }
            else if (idxAttr.NamedArguments[k].Key == GeneratorKnownNames.ArgIsUnique &&
                     idxAttr.NamedArguments[k].Value.Value is bool u)
            {
                isUnique = u;
            }
            else if (idxAttr.NamedArguments[k].Key == GeneratorKnownNames.ArgIsOrdered &&
                     idxAttr.NamedArguments[k].Value.Value is bool o)
            {
                isOrdered = o;
            }
        }

        if (isOrdered && !allComparable)
        {
            return null;
        }

        string handleName = $"IndexBy{string.Join("And", columnNames)}";
        if (!usedMemberNames.Add(handleName))
        {
            handleName = $"{handleName}_{indexOrdinal}";
            _ = usedMemberNames.Add(handleName);
        }

        return new IndexModel(
            indexOrdinal,
            SchemaModelHelpers.Fnv1a32($"{tableName}:{idxName}"),
            idxName,
            columnOrdinals,
            isUnique,
            isOrdered,
            handleName);
    }

    private static bool TryExtractForeignKey(
        ushort columnOrdinal,
        string columnName,
        ITypeSymbol memberType,
        bool isNullableColumn,
        AttributeData fkAttr,
        INamedTypeSymbol tableAttrSym,
        INamedTypeSymbol keyAttr,
        INamedTypeSymbol? guidSymbol,
        INamedTypeSymbol? readOnlyMemoryOpen,
        INamedTypeSymbol? bytes32Symbol,
        INamedTypeSymbol? blobIdSymbol,
        out ForeignKeyModel fkModel)
    {
        fkModel = default;
        if (fkAttr.ConstructorArguments.Length == 0 ||
            fkAttr.ConstructorArguments[0].Value is not INamedTypeSymbol principalType ||
            principalType.TypeKind != TypeKind.Struct ||
            !SchemaModelHelpers.HasAttribute(principalType, tableAttrSym))
        {
            return false;
        }

        ITypeSymbol expectedPrincipalKeyType = isNullableColumn &&
            memberType is INamedTypeSymbol nullableMember &&
            nullableMember.TypeArguments.Length == 1
            ? nullableMember.TypeArguments[0]
            : memberType;

        string principalTableName = principalType.Name;
        ImmutableArray<AttributeData> pAttrs = principalType.GetAttributes();
        for (int i = 0; i < pAttrs.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(pAttrs[i].AttributeClass, tableAttrSym))
            {
                continue;
            }

            if (pAttrs[i].ConstructorArguments.Length > 0 &&
                pAttrs[i].ConstructorArguments[0].Value is string ctorName &&
                !string.IsNullOrWhiteSpace(ctorName))
            {
                principalTableName = ctorName;
            }

            for (int n = 0; n < pAttrs[i].NamedArguments.Length; n++)
            {
                if (pAttrs[i].NamedArguments[n].Key == GeneratorKnownNames.ArgName &&
                    pAttrs[i].NamedArguments[n].Value.Value is string explicitName &&
                    !string.IsNullOrWhiteSpace(explicitName))
                {
                    principalTableName = explicitName;
                }
            }
        }

        ITypeSymbol? principalKeyType = null;
        int keyCount = 0;
        ImmutableArray<ISymbol> pMembers = principalType.GetMembers();
        for (int i = 0; i < pMembers.Length; i++)
        {
            if (!SchemaModelHelpers.TryGetColumnMember(pMembers[i], out ITypeSymbol? pt) || pt is null)
            {
                continue;
            }

            if (SchemaModelHelpers.HasAttribute(pMembers[i], keyAttr))
            {
                principalKeyType = pt;
                keyCount++;
            }
        }

        if (keyCount != 1 || principalKeyType is null || !SymbolEqualityComparer.Default.Equals(principalKeyType, expectedPrincipalKeyType))
        {
            return false;
        }

        if (!SchemaModelHelpers.TryMapColumnKind(
            principalKeyType,
            guidSymbol,
            readOnlyMemoryOpen,
            bytes32Symbol,
            blobIdSymbol,
            out _,
            out _,
            out string principalKeyTypeDisplay,
            out bool isComp,
            out bool pNullable) ||
            !isComp ||
            pNullable)
        {
            return false;
        }

        byte onDelete = 0;
        bool isOptional = false;
        for (int i = 0; i < fkAttr.NamedArguments.Length; i++)
        {
            KeyValuePair<string, TypedConstant> arg = fkAttr.NamedArguments[i];
            if (arg.Key == GeneratorKnownNames.ArgOnDelete && arg.Value.Value is byte b)
            {
                onDelete = b;
            }
            else if (arg.Key == GeneratorKnownNames.ArgIsOptional && arg.Value.Value is bool opt)
            {
                isOptional = opt;
            }
        }

        fkModel = new ForeignKeyModel(
            columnOrdinal,
            columnName,
            principalType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            principalTableName,
            SchemaModelHelpers.Fnv1a32(principalTableName),
            principalKeyTypeDisplay,
            onDelete,
            isOptional,
            isNullableColumn,
            -1);
        return true;
    }
}
