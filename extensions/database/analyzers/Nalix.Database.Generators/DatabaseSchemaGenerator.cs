// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Nalix.Database.Generators.Internal;

namespace Nalix.Database.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class DatabaseSchemaGenerator : IIncrementalGenerator
{
    public enum ColumnKind : byte
    {
        Boolean = 1,
        Byte = 2,
        SByte = 3,
        Int16 = 4,
        UInt16 = 5,
        Int32 = 6,
        UInt32 = 7,
        Int64 = 8,
        UInt64 = 9,
        Single = 10,
        Double = 11,
        Decimal = 12,
        Guid = 13,
        String = 14,
        Binary = 15,
        ReadOnlyBinary = 16
    }

    public readonly struct ColumnModel : IEquatable<ColumnModel>
    {
        public ushort Ordinal { get; }
        public string Name { get; }
        public string TypeDisplayName { get; }
        public ColumnKind Kind { get; }
        public int FixedSize { get; }
        public bool IsKey { get; }
        public bool IsAutoIncrement { get; }
        public bool IsNullable { get; }
        public string DefaultLiteralExpr { get; }

        public ColumnModel(
            ushort ordinal,
            string name,
            string typeDisplayName,
            ColumnKind kind,
            int fixedSize,
            bool isKey,
            bool isAutoIncrement,
            bool isNullable,
            string defaultLiteralExpr)
        {
            this.Ordinal = ordinal;
            this.Name = name;
            this.TypeDisplayName = typeDisplayName;
            this.Kind = kind;
            this.FixedSize = fixedSize;
            this.IsKey = isKey;
            this.IsAutoIncrement = isAutoIncrement;
            this.IsNullable = isNullable;
            this.DefaultLiteralExpr = defaultLiteralExpr;
        }

        public bool Equals(ColumnModel other)
            => this.Ordinal == other.Ordinal &&
               this.Name == other.Name &&
               this.TypeDisplayName == other.TypeDisplayName &&
               this.Kind == other.Kind &&
               this.FixedSize == other.FixedSize &&
               this.IsKey == other.IsKey &&
               this.IsAutoIncrement == other.IsAutoIncrement &&
               this.IsNullable == other.IsNullable &&
               this.DefaultLiteralExpr == other.DefaultLiteralExpr;

        public override bool Equals(object? obj) => obj is ColumnModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.Ordinal.GetHashCode();
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.Name);
                hash = (hash * 397) ^ (int)this.Kind;
                hash = (hash * 397) ^ (this.IsKey ? 1 : 0);
                hash = (hash * 397) ^ (this.IsNullable ? 1 : 0);
                return hash;
            }
        }
    }

    public readonly struct IndexModel : IEquatable<IndexModel>
    {
        public ushort IndexOrdinal { get; }
        public uint Id { get; }
        public string Name { get; }
        public ImmutableArray<ushort> ColumnOrdinals { get; }
        public bool IsUnique { get; }
        public bool IsOrdered { get; }
        public string HandlePropertyName { get; }

        public IndexModel(
            ushort indexOrdinal,
            uint id,
            string name,
            ImmutableArray<ushort> columnOrdinals,
            bool isUnique,
            bool isOrdered,
            string handlePropertyName)
        {
            this.IndexOrdinal = indexOrdinal;
            this.Id = id;
            this.Name = name;
            this.ColumnOrdinals = columnOrdinals;
            this.IsUnique = isUnique;
            this.IsOrdered = isOrdered;
            this.HandlePropertyName = handlePropertyName;
        }

        public bool Equals(IndexModel other)
        {
            if (this.IndexOrdinal != other.IndexOrdinal ||
                this.Id != other.Id ||
                this.Name != other.Name ||
                this.IsUnique != other.IsUnique ||
                this.IsOrdered != other.IsOrdered ||
                this.HandlePropertyName != other.HandlePropertyName ||
                this.ColumnOrdinals.Length != other.ColumnOrdinals.Length)
            {
                return false;
            }

            for (int i = 0; i < this.ColumnOrdinals.Length; i++)
            {
                if (this.ColumnOrdinals[i] != other.ColumnOrdinals[i])
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is IndexModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.IndexOrdinal;
                hash = (hash * 397) ^ (int)this.Id;
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.Name);
                hash = (hash * 397) ^ (this.IsUnique ? 1 : 0);
                hash = (hash * 397) ^ (this.IsOrdered ? 1 : 0);
                return hash;
            }
        }
    }

    public readonly struct ForeignKeyModel : IEquatable<ForeignKeyModel>
    {
        public ushort ColumnOrdinal { get; }
        public string ColumnName { get; }
        public string PrincipalTypeFullName { get; }
        public string PrincipalTableName { get; }
        public uint PrincipalTableId { get; }
        public string PrincipalKeyTypeDisplay { get; }
        public byte OnDeleteByte { get; }
        public bool IsOptional { get; }
        public bool IsNullableColumn { get; }
        public int DependentIndexOrdinal { get; }

        public ForeignKeyModel(
            ushort columnOrdinal,
            string columnName,
            string principalTypeFullName,
            string principalTableName,
            uint principalTableId,
            string principalKeyTypeDisplay,
            byte onDeleteByte,
            bool isOptional,
            bool isNullableColumn,
            int dependentIndexOrdinal)
        {
            this.ColumnOrdinal = columnOrdinal;
            this.ColumnName = columnName;
            this.PrincipalTypeFullName = principalTypeFullName;
            this.PrincipalTableName = principalTableName;
            this.PrincipalTableId = principalTableId;
            this.PrincipalKeyTypeDisplay = principalKeyTypeDisplay;
            this.OnDeleteByte = onDeleteByte;
            this.IsOptional = isOptional;
            this.IsNullableColumn = isNullableColumn;
            this.DependentIndexOrdinal = dependentIndexOrdinal;
        }

        public bool Equals(ForeignKeyModel other)
            => this.ColumnOrdinal == other.ColumnOrdinal &&
               this.ColumnName == other.ColumnName &&
               this.PrincipalTypeFullName == other.PrincipalTypeFullName &&
               this.PrincipalTableName == other.PrincipalTableName &&
               this.PrincipalTableId == other.PrincipalTableId &&
               this.PrincipalKeyTypeDisplay == other.PrincipalKeyTypeDisplay &&
               this.OnDeleteByte == other.OnDeleteByte &&
               this.IsOptional == other.IsOptional &&
               this.IsNullableColumn == other.IsNullableColumn &&
               this.DependentIndexOrdinal == other.DependentIndexOrdinal;

        public override bool Equals(object? obj) => obj is ForeignKeyModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.ColumnOrdinal;
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.ColumnName);
                hash = (hash * 397) ^ (int)this.PrincipalTableId;
                hash = (hash * 397) ^ this.OnDeleteByte;
                return hash;
            }
        }
    }

    public readonly struct TableDeclarationModel : IEquatable<TableDeclarationModel>
    {
        public string NamespaceName { get; }
        public string TypeName { get; }
        public string AccessibilityKeyword { get; }
        public string TableName { get; }
        public uint TableId { get; }
        public bool IsEphemeral { get; }
        public int KeyColumnOrdinal { get; }
        public ImmutableArray<ColumnModel> Columns { get; }
        public ImmutableArray<IndexModel> Indexes { get; }
        public ImmutableArray<ForeignKeyModel> ForeignKeys { get; }

        public TableDeclarationModel(
            string namespaceName,
            string typeName,
            string accessibilityKeyword,
            string tableName,
            uint tableId,
            bool isEphemeral,
            int keyColumnOrdinal,
            ImmutableArray<ColumnModel> columns,
            ImmutableArray<IndexModel> indexes,
            ImmutableArray<ForeignKeyModel> foreignKeys)
        {
            this.NamespaceName = namespaceName;
            this.TypeName = typeName;
            this.AccessibilityKeyword = accessibilityKeyword;
            this.TableName = tableName;
            this.TableId = tableId;
            this.IsEphemeral = isEphemeral;
            this.KeyColumnOrdinal = keyColumnOrdinal;
            this.Columns = columns;
            this.Indexes = indexes;
            this.ForeignKeys = foreignKeys;
        }

        public bool Equals(TableDeclarationModel other)
        {
            if (this.NamespaceName != other.NamespaceName ||
                this.TypeName != other.TypeName ||
                this.AccessibilityKeyword != other.AccessibilityKeyword ||
                this.TableName != other.TableName ||
                this.TableId != other.TableId ||
                this.IsEphemeral != other.IsEphemeral ||
                this.KeyColumnOrdinal != other.KeyColumnOrdinal ||
                this.Columns.Length != other.Columns.Length ||
                this.Indexes.Length != other.Indexes.Length ||
                this.ForeignKeys.Length != other.ForeignKeys.Length)
            {
                return false;
            }

            for (int i = 0; i < this.Columns.Length; i++)
            {
                if (!this.Columns[i].Equals(other.Columns[i]))
                {
                    return false;
                }
            }

            for (int i = 0; i < this.Indexes.Length; i++)
            {
                if (!this.Indexes[i].Equals(other.Indexes[i]))
                {
                    return false;
                }
            }

            for (int i = 0; i < this.ForeignKeys.Length; i++)
            {
                if (!this.ForeignKeys[i].Equals(other.ForeignKeys[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is TableDeclarationModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = StringComparer.Ordinal.GetHashCode(this.NamespaceName);
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.TypeName);
                hash = (hash * 397) ^ (int)this.TableId;
                return hash;
            }
        }
    }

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
                if (arg.Key == "Name" && arg.Value.Value is string explicitName && !string.IsNullOrWhiteSpace(explicitName))
                {
                    tableName = explicitName;
                }
                else if (arg.Key == "IsEphemeral" && arg.Value.Value is bool eph)
                {
                    isEphemeral = eph;
                }
            }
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
            if (!TryGetColumnMember(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

            if (!TryMapColumnKind(memberType, out ColumnKind kind, out int fixedSize, out string typeDisplay, out bool isComparable, out bool isNullable))
            {
                return default;
            }

            bool isKey = HasAttribute(member, keyAttr);
            if (isKey)
            {
                if (!isComparable || isNullable)
                {
                    return default;
                }

                keyColumnOrdinal = columnsBuilder.Count;
                keyCount++;
            }

            bool isAutoInc = autoIncAttr is not null && HasAttribute(member, autoIncAttr);
            if (isAutoInc && isNullable)
            {
                return default;
            }

            string defaultLiteral = colDefaultAttr is not null
                ? ExtractDefaultLiteral(member, colDefaultAttr, kind)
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
                if (!SymbolEqualityComparer.Default.Equals(idxAttr.AttributeClass, indexAttr))
                {
                    continue;
                }

                if (idxAttr.ConstructorArguments.Length == 0)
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
                    if (currentCols[colOrdinal].IsNullable ||
                        currentCols[colOrdinal].Kind is ColumnKind.Binary or ColumnKind.ReadOnlyBinary)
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
            Fnv1a32(tableName),
            isEphemeral,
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
            if (idxAttr.NamedArguments[k].Key == "Name" &&
                idxAttr.NamedArguments[k].Value.Value is string n &&
                !string.IsNullOrWhiteSpace(n))
            {
                idxName = n;
            }
            else if (idxAttr.NamedArguments[k].Key == "IsUnique" &&
                     idxAttr.NamedArguments[k].Value.Value is bool u)
            {
                isUnique = u;
            }
            else if (idxAttr.NamedArguments[k].Key == "IsOrdered" &&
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
            Fnv1a32($"{tableName}:{idxName}"),
            idxName,
            columnOrdinals,
            isUnique,
            isOrdered,
            handleName);
    }

    private static void EmitTable(SourceProductionContext context, TableDeclarationModel model)
    {
        ColumnModel keyCol = model.Columns[model.KeyColumnOrdinal];
        StringBuilder sb = new(4096);
        _ = sb.AppendLine("// <auto-generated />");
        _ = sb.AppendLine("#pragma warning disable");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();
        _ = sb.AppendLine("using System;");
        _ = sb.AppendLine("using System.Text;");
        _ = sb.AppendLine("using Nalix.Codec.Extensions;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Attributes;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Exceptions;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Primitives;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Schema;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Serialization;");
        _ = sb.AppendLine("using Nalix.Environment.Memory;");
        _ = sb.AppendLine();

        if (!string.IsNullOrEmpty(model.NamespaceName))
        {
            _ = sb.Append("namespace ").Append(model.NamespaceName).AppendLine(";");
            _ = sb.AppendLine();
        }

        _ = sb.Append(model.AccessibilityKeyword)
            .Append(" partial struct ")
            .Append(model.TypeName)
            .Append(" : IKeyedTableRow<")
            .Append(model.TypeName)
            .Append(", ")
            .Append(keyCol.TypeDisplayName)
            .AppendLine(">");
        _ = sb.AppendLine("{");

        // Static Schema
        _ = sb.AppendLine("    private static readonly TableSchema s_tableSchema = new(");
        _ = sb.Append("        new TableId(").Append(model.TableId).AppendLine("U),");
        _ = sb.Append("        \"").Append(Escape(model.TableName)).AppendLine("\",");
        _ = sb.Append("        isEphemeral: ").Append(model.IsEphemeral ? "true" : "false").AppendLine(",");
        _ = sb.Append("        keyColumnOrdinal: ").Append(model.KeyColumnOrdinal).AppendLine(",");
        _ = sb.AppendLine("        columns: new ColumnSchema[]");
        _ = sb.AppendLine("        {");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            string schemaDataType = col.Kind == ColumnKind.ReadOnlyBinary
                ? "Binary"
                : col.Kind.ToString();
            _ = sb.Append("            new ColumnSchema(")
                .Append(col.Ordinal).Append(", ")
                .Append("\"").Append(Escape(col.Name)).Append("\", ")
                .Append("ColumnDataType.").Append(schemaDataType).Append(", ")
                .Append(col.IsKey ? "true" : "false").Append(", ")
                .Append(col.IsAutoIncrement ? "true" : "false").Append(", ")
                .Append(col.IsNullable ? "true" : "false")
                .Append(')')
                .AppendLine(i + 1 < model.Columns.Length ? "," : string.Empty);
        }
        _ = sb.AppendLine("        },");
        _ = sb.AppendLine("        indexes: new IndexSchema[]");
        _ = sb.AppendLine("        {");
        for (int i = 0; i < model.Indexes.Length; i++)
        {
            IndexModel idx = model.Indexes[i];
            _ = sb.Append("            new IndexSchema(new IndexId(")
                .Append(idx.Id).Append("U), ")
                .Append("\"").Append(Escape(idx.Name)).Append("\", new ushort[] { ");
            for (int c = 0; c < idx.ColumnOrdinals.Length; c++)
            {
                if (c > 0)
                {
                    _ = sb.Append(", ");
                }

                _ = sb.Append(idx.ColumnOrdinals[c]);
            }

            _ = sb.Append(" }, ")
                .Append(idx.IsUnique ? "true" : "false").Append(", ")
                .Append(idx.IsOrdered ? "true" : "false")
                .Append(')')
                .AppendLine(i + 1 < model.Indexes.Length ? "," : string.Empty);
        }
        _ = sb.AppendLine("        },");
        _ = sb.AppendLine("        foreignKeys: new ForeignKeySchema[]");
        _ = sb.AppendLine("        {");
        for (int i = 0; i < model.ForeignKeys.Length; i++)
        {
            ForeignKeyModel fk = model.ForeignKeys[i];
            _ = sb.Append("            new ForeignKeySchema(")
                .Append(fk.ColumnOrdinal).Append(", ")
                .Append("\"").Append(Escape(fk.ColumnName)).Append("\", ")
                .Append("new TableId(").Append(fk.PrincipalTableId).Append("U), ")
                .Append("\"").Append(Escape(fk.PrincipalTableName)).Append("\", ")
                .Append("(ReferentialAction)").Append(fk.OnDeleteByte).Append(", ")
                .Append(fk.IsOptional ? "true" : "false").Append(", ")
                .Append(fk.DependentIndexOrdinal)
                .Append(')')
                .AppendLine(i + 1 < model.ForeignKeys.Length ? "," : string.Empty);
        }
        _ = sb.AppendLine("        });");
        _ = sb.AppendLine();

        _ = sb.AppendLine("    public static TableSchema Schema => s_tableSchema;");
        _ = sb.Append("    public static string TableName => \"").Append(Escape(model.TableName)).AppendLine("\";");
        _ = sb.Append("    public static ").Append(keyCol.TypeDisplayName).Append(" GetKey(in ").Append(model.TypeName).Append(" row) => row.").Append(keyCol.Name).AppendLine(";");
        _ = sb.Append("    public static void SetKey(ref ").Append(model.TypeName).Append(" row, ").Append(keyCol.TypeDisplayName).Append(" key) => row.").Append(keyCol.Name).AppendLine(" = key;");
        _ = sb.Append("    public static TResult AcceptRowBinder<TResult>(ITableRowBinder<TResult> binder) => binder.Bind<")
            .Append(keyCol.TypeDisplayName).Append(", ").Append(model.TypeName).AppendLine(">();");

        for (int i = 0; i < model.Indexes.Length; i++)
        {
            IndexModel idx = model.Indexes[i];
            string keyTypeExpr = BuildIndexKeyTypeExpr(model.Columns, idx.ColumnOrdinals);
            _ = sb.Append("    public static TableIndexHandle<")
                .Append(model.TypeName).Append(", ").Append(keyTypeExpr).Append("> ")
                .Append(idx.HandlePropertyName)
                .Append(" => new(")
                .Append(idx.IndexOrdinal).Append(", \"")
                .Append(Escape(idx.Name)).Append("\", ")
                .Append(idx.IsUnique ? "true" : "false").Append(", ")
                .Append(idx.IsOrdered ? "true" : "false")
                .AppendLine(");");
        }
        _ = sb.AppendLine();

        // CreateIndexes
        _ = sb.Append("    public static ITableIndex<").Append(model.TypeName).AppendLine(">[] CreateIndexes()");
        _ = sb.AppendLine("    {");
        if (model.Indexes.Length == 0)
        {
            _ = sb.Append("        return Array.Empty<ITableIndex<").Append(model.TypeName).AppendLine(">>();");
        }
        else
        {
            _ = sb.Append("        return new ITableIndex<").Append(model.TypeName).AppendLine(">[]");
            _ = sb.AppendLine("        {");
            for (int i = 0; i < model.Indexes.Length; i++)
            {
                IndexModel idx = model.Indexes[i];
                string keyTypeExpr = BuildIndexKeyTypeExpr(model.Columns, idx.ColumnOrdinals);
                string selectorExpr = BuildIndexSelectorExpr(model.Columns, idx.ColumnOrdinals);
                string indexTypeName = idx.IsOrdered ? "OrderedTableIndex" : "TableIndex";
                _ = sb.Append("            new ").Append(indexTypeName).Append('<')
                    .Append(model.TypeName).Append(", ").Append(keyTypeExpr)
                    .Append(">(s_tableSchema.Indexes[").Append(i).Append("], static (in ")
                    .Append(model.TypeName).Append(" r) => ").Append(selectorExpr).Append(')')
                    .AppendLine(i + 1 < model.Indexes.Length ? "," : string.Empty);
            }
            _ = sb.AppendLine("        };");
        }
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // CreateForeignKeys
        _ = sb.Append("    public static ITableForeignKeyMetadata<").Append(model.TypeName).AppendLine(">[] CreateForeignKeys()");
        _ = sb.AppendLine("    {");
        if (model.ForeignKeys.Length == 0)
        {
            _ = sb.Append("        return Array.Empty<ITableForeignKeyMetadata<").Append(model.TypeName).AppendLine(">>();");
        }
        else
        {
            _ = sb.Append("        return new ITableForeignKeyMetadata<").Append(model.TypeName).AppendLine(">[]");
            _ = sb.AppendLine("        {");
            for (int i = 0; i < model.ForeignKeys.Length; i++)
            {
                _ = sb.Append("            new FkMeta_").Append(i).Append("(s_tableSchema.ForeignKeys[").Append(i).Append("])")
                    .AppendLine(i + 1 < model.ForeignKeys.Length ? "," : string.Empty);
            }
            _ = sb.AppendLine("        };");
        }
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        for (int i = 0; i < model.ForeignKeys.Length; i++)
        {
            ForeignKeyModel fk = model.ForeignKeys[i];
            _ = sb.Append("    private sealed class FkMeta_").Append(i).Append("(ForeignKeySchema schema) : ITableForeignKeyMetadata<").Append(model.TypeName).AppendLine(">");
            _ = sb.AppendLine("    {");
            _ = sb.AppendLine("        public ForeignKeySchema Schema => schema;");
            _ = sb.Append("        public TResult Accept<TResult>(IForeignKeyBinder<").Append(model.TypeName).AppendLine(", TResult> binder)");
            string bindMethod = fk.IsNullableColumn ? "BindNullable" : "Bind";
            string resetExpr = fk.IsNullableColumn ? "null" : "default!";
            _ = sb.Append("            => binder.").Append(bindMethod).Append('<').Append(fk.PrincipalKeyTypeDisplay).Append(", ").Append(fk.PrincipalTypeFullName).AppendLine(">(");
            _ = sb.AppendLine("                schema,");
            _ = sb.Append("                static (in ").Append(model.TypeName).Append(" r) => r.").Append(fk.ColumnName).AppendLine(",");
            _ = sb.Append("                static (ref ").Append(model.TypeName).Append(" r) => r.").Append(fk.ColumnName).Append(" = ").Append(resetExpr).AppendLine(",");
            _ = sb.Append("                ").Append(fk.DependentIndexOrdinal).AppendLine(");");
            _ = sb.AppendLine("    }");
            _ = sb.AppendLine();
        }

        // GetSerializedSize
        _ = sb.Append("    public static int GetSerializedSize(in ").Append(model.TypeName).AppendLine(" row)");
        _ = sb.AppendLine("    {");
        int fixedSum = 0;
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            if (col.IsNullable)
            {
                fixedSum += 1;
            }
            else if (col.Kind is not ColumnKind.String and not ColumnKind.Binary and not ColumnKind.ReadOnlyBinary)
            {
                fixedSum += col.FixedSize;
            }
        }
        _ = sb.Append("        int total = ").Append(fixedSum).AppendLine(";");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            if (col.IsNullable)
            {
                _ = sb.Append("        if (row.").Append(col.Name).Append(".HasValue) { total += ").Append(col.FixedSize).AppendLine("; }");
            }
            else if (col.Kind == ColumnKind.String)
            {
                _ = sb.Append("        total += 4 + (row.").Append(col.Name).Append(" is null ? 0 : Encoding.UTF8.GetByteCount(row.").Append(col.Name).AppendLine("));");
            }
            else if (col.Kind == ColumnKind.Binary)
            {
                _ = sb.Append("        total += 4 + (row.").Append(col.Name).Append(" is null ? 0 : row.").Append(col.Name).AppendLine(".Length);");
            }
            else if (col.Kind == ColumnKind.ReadOnlyBinary)
            {
                _ = sb.Append("        total += 4 + row.").Append(col.Name).AppendLine(".Length;");
            }
        }
        _ = sb.AppendLine("        return total;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // Write
        _ = sb.Append("    public static void Write(ref DataWriter writer, in ").Append(model.TypeName).AppendLine(" row)");
        _ = sb.AppendLine("    {");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            EmitWrite(sb, model.Columns[i]);
        }
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // Read
        _ = sb.Append("    public static ").Append(model.TypeName).AppendLine(" Read(ref DataReader reader)");
        _ = sb.AppendLine("    {");
        _ = sb.Append("        ").Append(model.TypeName).AppendLine(" row = default;");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            EmitRead(sb, model.Columns[i]);
        }
        _ = sb.AppendLine("        if (reader.IsFailed)");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            throw new DatabaseCorruptionException(\"Failed to deserialize row from binary stream.\");");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        return row;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // ReadCompatible
        _ = sb.Append("    public static ").Append(model.TypeName).AppendLine(" ReadCompatible(ref DataReader reader, ReadOnlySpan<ColumnSchema> sourceColumns)");
        _ = sb.AppendLine("    {");
        _ = sb.Append("        ").Append(model.TypeName).AppendLine(" row = default;");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            if (!string.IsNullOrEmpty(col.DefaultLiteralExpr))
            {
                _ = sb.Append("        row.").Append(col.Name).Append(" = ").Append(col.DefaultLiteralExpr).AppendLine(";");
            }
        }
        _ = sb.AppendLine("        for (int i = 0; i < sourceColumns.Length; i++)");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            ColumnSchema srcCol = sourceColumns[i];");
        _ = sb.AppendLine("            switch (srcCol.Name)");
        _ = sb.AppendLine("            {");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            string compatMethod = GetCompatibleReaderMethod(col.Kind, col.IsNullable);
            _ = sb.Append("                case \"").Append(Escape(col.Name)).AppendLine("\":");
            if (col.Kind is ColumnKind.String or ColumnKind.Binary or ColumnKind.ReadOnlyBinary)
            {
                _ = sb.Append("                    row.").Append(col.Name).Append(" = ChangeBatchFormat.").Append(compatMethod).AppendLine("(ref reader, srcCol.DataType);");
            }
            else
            {
                _ = sb.Append("                    row.").Append(col.Name).Append(" = ChangeBatchFormat.").Append(compatMethod).AppendLine("(ref reader, srcCol.DataType, srcCol.IsNullable);");
            }
            _ = sb.AppendLine("                    break;");
        }
        _ = sb.AppendLine("                default:");
        _ = sb.AppendLine("                    ChangeBatchFormat.SkipColumnValue(ref reader, srcCol.DataType, srcCol.IsNullable);");
        _ = sb.AppendLine("                    break;");
        _ = sb.AppendLine("            }");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        if (reader.IsFailed)");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            throw new DatabaseCorruptionException(\"Failed to deserialize compatible row from binary stream.\");");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        return row;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine("}");

        string hintPrefix = string.IsNullOrEmpty(model.NamespaceName)
            ? model.TypeName
            : $"{model.NamespaceName}.{model.TypeName}";
        context.AddSource($"{hintPrefix}.TableRow.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitWrite(StringBuilder sb, ColumnModel col)
    {
        if (col.IsNullable)
        {
            _ = sb.Append("        if (!row.").Append(col.Name).AppendLine(".HasValue)");
            _ = sb.AppendLine("        {");
            _ = sb.AppendLine("            writer.Write((byte)0);");
            _ = sb.AppendLine("        }");
            _ = sb.AppendLine("        else");
            _ = sb.AppendLine("        {");
            _ = sb.AppendLine("            writer.Write((byte)1);");
            EmitWriteValue(sb, col, $"row.{col.Name}.Value", "            ");
            _ = sb.AppendLine("        }");
            return;
        }

        EmitWriteValue(sb, col, $"row.{col.Name}", "        ");
    }

    private static void EmitWriteValue(StringBuilder sb, ColumnModel col, string valueExpr, string indent)
    {
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
            case ColumnKind.Byte:
            case ColumnKind.SByte:
            case ColumnKind.Int16:
            case ColumnKind.UInt16:
            case ColumnKind.Int32:
            case ColumnKind.UInt32:
            case ColumnKind.Int64:
            case ColumnKind.UInt64:
            case ColumnKind.Single:
            case ColumnKind.Double:
                _ = sb.Append(indent).Append("writer.Write(").Append(valueExpr).AppendLine(");");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append(indent).Append("Span<int> decBits_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append(indent).Append("_ = decimal.GetBits(").Append(valueExpr).Append(", decBits_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[0]);");
                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[1]);");
                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[2]);");
                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[3]);");
                break;
            case ColumnKind.Guid:
                _ = sb.Append(indent).AppendLine("writer.Expand(16);");
                _ = sb.Append(indent).Append("_ = ").Append(valueExpr).AppendLine(".TryWriteBytes(writer.FreeBuffer.Slice(0, 16));");
                _ = sb.Append(indent).AppendLine("writer.Advance(16);");
                break;
            case ColumnKind.String:
                _ = sb.Append(indent).Append("if (").Append(valueExpr).AppendLine(" is null)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).AppendLine("    writer.Write(-1);");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).Append("else if (").Append(valueExpr).AppendLine(".Length == 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).AppendLine("    writer.Write(0);");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    int strBytes_").Append(col.Ordinal).Append(" = Encoding.UTF8.GetByteCount(").Append(valueExpr).AppendLine(");");
                _ = sb.Append(indent).Append("    writer.Write(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("    writer.Expand(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("    _ = Encoding.UTF8.GetBytes(").Append(valueExpr).Append(".AsSpan(), writer.FreeBuffer.Slice(0, strBytes_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent).Append("    writer.Advance(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case ColumnKind.Binary:
                _ = sb.Append(indent).Append("if (").Append(valueExpr).AppendLine(" is null)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).AppendLine("    writer.Write(-1);");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    writer.Write(").Append(valueExpr).AppendLine(".Length);");
                _ = sb.Append(indent).Append("    writer.Write((ReadOnlySpan<byte>)").Append(valueExpr).AppendLine(".AsSpan());");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case ColumnKind.ReadOnlyBinary:
                _ = sb.Append(indent).Append("writer.Write(").Append(valueExpr).AppendLine(".Length);");
                _ = sb.Append(indent).Append("if (!").Append(valueExpr).AppendLine(".IsEmpty)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    writer.Write(").Append(valueExpr).AppendLine(".Span);");
                _ = sb.Append(indent).AppendLine("}");
                break;
        }
    }

    private static void EmitRead(StringBuilder sb, ColumnModel col)
    {
        if (col.IsNullable)
        {
            _ = sb.AppendLine("        if (reader.ReadByte() == 0)");
            _ = sb.AppendLine("        {");
            _ = sb.Append("            row.").Append(col.Name).AppendLine(" = null;");
            _ = sb.AppendLine("        }");
            _ = sb.AppendLine("        else");
            _ = sb.AppendLine("        {");
            EmitReadValue(sb, col, "            ");
            _ = sb.AppendLine("        }");
            return;
        }

        EmitReadValue(sb, col, "        ");
    }

    private static void EmitReadValue(StringBuilder sb, ColumnModel col, string indent)
    {
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadBoolean();");
                break;
            case ColumnKind.Byte:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadByte();");
                break;
            case ColumnKind.SByte:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadSByte();");
                break;
            case ColumnKind.Int16:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadInt16();");
                break;
            case ColumnKind.UInt16:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadUInt16();");
                break;
            case ColumnKind.Int32:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadInt32();");
                break;
            case ColumnKind.UInt32:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadUInt32();");
                break;
            case ColumnKind.Int64:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadInt64();");
                break;
            case ColumnKind.UInt64:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadUInt64();");
                break;
            case ColumnKind.Single:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadSingle();");
                break;
            case ColumnKind.Double:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadDouble();");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append(indent).Append("Span<int> decRead_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[0] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[1] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[2] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[3] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("row.").Append(col.Name).Append(" = new decimal(decRead_").Append(col.Ordinal).AppendLine(");");
                break;
            case ColumnKind.Guid:
                _ = sb.Append(indent).AppendLine("if (reader.BytesRemaining < 16) { throw new DatabaseCorruptionException(\"Truncated Guid column.\"); }");
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = new Guid(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(16), 16));");
                _ = sb.Append(indent).AppendLine("reader.Advance(16);");
                break;
            case ColumnKind.String:
                _ = sb.Append(indent).Append("int strLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent).Append("if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated string length.\"); }").AppendLine();
                _ = sb.Append(indent).Append("if (strLen_").Append(col.Ordinal).AppendLine(" < 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).AppendLine(" = null!;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).Append("else if (strLen_").Append(col.Ordinal).AppendLine(" == 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).AppendLine(" = string.Empty;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    if (reader.BytesRemaining < strLen_").Append(col.Ordinal).AppendLine(") { throw new DatabaseCorruptionException(\"Truncated string payload.\"); }");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).Append(" = Encoding.UTF8.GetString(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(strLen_").Append(col.Ordinal).Append("), strLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent).Append("    reader.Advance(strLen_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case ColumnKind.Binary:
                _ = sb.Append(indent).Append("int binLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent).Append("if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary length.\"); }").AppendLine();
                _ = sb.Append(indent).Append("if (binLen_").Append(col.Ordinal).AppendLine(" < 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).AppendLine(" = null!;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).Append(" = reader.ReadBytes(binLen_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("    if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary payload.\"); }").AppendLine();
                _ = sb.Append(indent).AppendLine("}");
                break;
            case ColumnKind.ReadOnlyBinary:
                _ = sb.Append(indent).Append("int romLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent).Append("if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary length.\"); }").AppendLine();
                _ = sb.Append(indent).Append("if (romLen_").Append(col.Ordinal).AppendLine(" < 0) { throw new DatabaseCorruptionException(\"Invalid negative ReadOnlyMemory length.\"); }");
                _ = sb.Append(indent).Append("if (romLen_").Append(col.Ordinal).AppendLine(" == 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).AppendLine(" = global::System.ReadOnlyMemory<byte>.Empty;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).Append(" = new global::System.ReadOnlyMemory<byte>(reader.ReadBytes(romLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent).Append("    if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary payload.\"); }").AppendLine();
                _ = sb.Append(indent).AppendLine("}");
                break;
        }
    }

    private static bool TryGetColumnMember(ISymbol member, out ITypeSymbol? memberType)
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

    private static bool TryMapColumnKind(
        ITypeSymbol type,
        out ColumnKind kind,
        out int fixedSize,
        out string typeDisplay,
        out bool isComparable,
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
                kind = ColumnKind.Boolean;
                fixedSize = 1;
                typeDisplay = isNullable ? "bool?" : "bool";
                isComparable = true;
                return true;
            case SpecialType.System_Byte:
                kind = ColumnKind.Byte;
                fixedSize = 1;
                typeDisplay = isNullable ? "byte?" : "byte";
                isComparable = true;
                return true;
            case SpecialType.System_SByte:
                kind = ColumnKind.SByte;
                fixedSize = 1;
                typeDisplay = isNullable ? "sbyte?" : "sbyte";
                isComparable = true;
                return true;
            case SpecialType.System_Int16:
                kind = ColumnKind.Int16;
                fixedSize = 2;
                typeDisplay = isNullable ? "short?" : "short";
                isComparable = true;
                return true;
            case SpecialType.System_UInt16:
                kind = ColumnKind.UInt16;
                fixedSize = 2;
                typeDisplay = isNullable ? "ushort?" : "ushort";
                isComparable = true;
                return true;
            case SpecialType.System_Int32:
                kind = ColumnKind.Int32;
                fixedSize = 4;
                typeDisplay = isNullable ? "int?" : "int";
                isComparable = true;
                return true;
            case SpecialType.System_UInt32:
                kind = ColumnKind.UInt32;
                fixedSize = 4;
                typeDisplay = isNullable ? "uint?" : "uint";
                isComparable = true;
                return true;
            case SpecialType.System_Int64:
                kind = ColumnKind.Int64;
                fixedSize = 8;
                typeDisplay = isNullable ? "long?" : "long";
                isComparable = true;
                return true;
            case SpecialType.System_UInt64:
                kind = ColumnKind.UInt64;
                fixedSize = 8;
                typeDisplay = isNullable ? "ulong?" : "ulong";
                isComparable = true;
                return true;
            case SpecialType.System_Single:
                kind = ColumnKind.Single;
                fixedSize = 4;
                typeDisplay = isNullable ? "float?" : "float";
                isComparable = true;
                return true;
            case SpecialType.System_Double:
                kind = ColumnKind.Double;
                fixedSize = 8;
                typeDisplay = isNullable ? "double?" : "double";
                isComparable = true;
                return true;
            case SpecialType.System_Decimal:
                kind = ColumnKind.Decimal;
                fixedSize = 16;
                typeDisplay = isNullable ? "decimal?" : "decimal";
                isComparable = true;
                return true;
            case SpecialType.System_String:
                if (isNullable)
                {
                    break;
                }

                kind = ColumnKind.String;
                fixedSize = 4;
                typeDisplay = "string";
                isComparable = true;
                return true;
        }

        if (!isNullable &&
            type is IArrayTypeSymbol arrayType &&
            arrayType.Rank == 1 &&
            arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            kind = ColumnKind.Binary;
            fixedSize = 4;
            typeDisplay = "byte[]";
            isComparable = false;
            return true;
        }

        if (!isNullable &&
            type is INamedTypeSymbol romType &&
            romType.IsGenericType &&
            romType.TypeArguments.Length == 1 &&
            romType.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            romType.OriginalDefinition.ToDisplayString() == "System.ReadOnlyMemory<T>")
        {
            kind = ColumnKind.ReadOnlyBinary;
            fixedSize = 4;
            typeDisplay = "global::System.ReadOnlyMemory<byte>";
            isComparable = false;
            return true;
        }

        if (type.ToDisplayString() == "System.Guid")
        {
            kind = ColumnKind.Guid;
            fixedSize = 16;
            typeDisplay = isNullable ? "global::System.Guid?" : "global::System.Guid";
            isComparable = true;
            return true;
        }

        kind = default;
        fixedSize = 0;
        typeDisplay = string.Empty;
        isComparable = false;
        return false;
    }

    private static string BuildIndexKeyTypeExpr(ImmutableArray<ColumnModel> columns, ImmutableArray<ushort> columnOrdinals)
    {
        if (columnOrdinals.Length == 1)
        {
            return columns[columnOrdinals[0]].TypeDisplayName;
        }

        StringBuilder sb = new("(");
        for (int i = 0; i < columnOrdinals.Length; i++)
        {
            if (i > 0)
            {
                _ = sb.Append(", ");
            }

            _ = sb.Append(columns[columnOrdinals[i]].TypeDisplayName);
        }

        _ = sb.Append(')');
        return sb.ToString();
    }

    private static string BuildIndexSelectorExpr(ImmutableArray<ColumnModel> columns, ImmutableArray<ushort> columnOrdinals)
    {
        if (columnOrdinals.Length == 1)
        {
            return $"r.{columns[columnOrdinals[0]].Name}";
        }

        StringBuilder sb = new("(");
        for (int i = 0; i < columnOrdinals.Length; i++)
        {
            if (i > 0)
            {
                _ = sb.Append(", ");
            }

            _ = sb.Append("r.").Append(columns[columnOrdinals[i]].Name);
        }

        _ = sb.Append(')');
        return sb.ToString();
    }

    private static string GetCompatibleReaderMethod(ColumnKind kind, bool isNullable)
    {
        if (isNullable)
        {
            return kind switch
            {
                ColumnKind.Boolean => "ReadNullableBooleanCompatible",
                ColumnKind.Byte => "ReadNullableByteCompatible",
                ColumnKind.SByte => "ReadNullableSByteCompatible",
                ColumnKind.Int16 => "ReadNullableInt16Compatible",
                ColumnKind.UInt16 => "ReadNullableUInt16Compatible",
                ColumnKind.Int32 => "ReadNullableInt32Compatible",
                ColumnKind.UInt32 => "ReadNullableUInt32Compatible",
                ColumnKind.Int64 => "ReadNullableInt64Compatible",
                ColumnKind.UInt64 => "ReadNullableUInt64Compatible",
                ColumnKind.Single => "ReadNullableSingleCompatible",
                ColumnKind.Double => "ReadNullableDoubleCompatible",
                ColumnKind.Decimal => "ReadNullableDecimalCompatible",
                ColumnKind.Guid => "ReadNullableGuidCompatible",
                _ => "ReadNullableInt32Compatible"
            };
        }

        return kind switch
        {
            ColumnKind.Boolean => "ReadBooleanCompatible",
            ColumnKind.Byte => "ReadByteCompatible",
            ColumnKind.SByte => "ReadSByteCompatible",
            ColumnKind.Int16 => "ReadInt16Compatible",
            ColumnKind.UInt16 => "ReadUInt16Compatible",
            ColumnKind.Int32 => "ReadInt32Compatible",
            ColumnKind.UInt32 => "ReadUInt32Compatible",
            ColumnKind.Int64 => "ReadInt64Compatible",
            ColumnKind.UInt64 => "ReadUInt64Compatible",
            ColumnKind.Single => "ReadSingleCompatible",
            ColumnKind.Double => "ReadDoubleCompatible",
            ColumnKind.Decimal => "ReadDecimalCompatible",
            ColumnKind.Guid => "ReadGuidCompatible",
            ColumnKind.String => "ReadStringCompatible",
            ColumnKind.Binary => "ReadByteArrayCompatible",
            ColumnKind.ReadOnlyBinary => "ReadMemoryCompatible",
            _ => "ReadInt32Compatible"
        };
    }

    private static string ExtractDefaultLiteral(ISymbol member, INamedTypeSymbol colDefaultAttr, ColumnKind kind)
    {
        ImmutableArray<AttributeData> attrs = member.GetAttributes();
        for (int i = 0; i < attrs.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(attrs[i].AttributeClass, colDefaultAttr))
            {
                continue;
            }

            if (attrs[i].ConstructorArguments.Length == 0)
            {
                return string.Empty;
            }

            object? val = attrs[i].ConstructorArguments[0].Value;
            return val switch
            {
                bool b => b ? "true" : "false",
                byte u8 when kind == ColumnKind.Byte => $"(byte){u8}",
                sbyte i8 when kind == ColumnKind.SByte => $"(sbyte){i8}",
                short i16 when kind == ColumnKind.Int16 => $"(short){i16}",
                ushort u16 when kind == ColumnKind.UInt16 => $"(ushort){u16}",
                int i32 => i32.ToString(System.Globalization.CultureInfo.InvariantCulture),
                uint u32 => $"{u32.ToString(System.Globalization.CultureInfo.InvariantCulture)}U",
                long i64 => $"{i64.ToString(System.Globalization.CultureInfo.InvariantCulture)}L",
                ulong u64 => $"{u64.ToString(System.Globalization.CultureInfo.InvariantCulture)}UL",
                float f32 => $"{f32.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}F",
                double f64 => $"{f64.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}D",
                string s => $"\"{Escape(s)}\"",
                _ => string.Empty
            };
        }

        return string.Empty;
    }

    private static bool TryExtractForeignKey(
        ushort columnOrdinal,
        string columnName,
        ITypeSymbol memberType,
        bool isNullableColumn,
        AttributeData fkAttr,
        INamedTypeSymbol tableAttrSym,
        INamedTypeSymbol keyAttr,
        out ForeignKeyModel fkModel)
    {
        fkModel = default;
        if (fkAttr.ConstructorArguments.Length == 0 ||
            fkAttr.ConstructorArguments[0].Value is not INamedTypeSymbol principalType ||
            principalType.TypeKind != TypeKind.Struct ||
            !HasAttribute(principalType, tableAttrSym))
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
                if (pAttrs[i].NamedArguments[n].Key == "Name" &&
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
            if (!TryGetColumnMember(pMembers[i], out ITypeSymbol? pt) || pt is null)
            {
                continue;
            }

            if (HasAttribute(pMembers[i], keyAttr))
            {
                principalKeyType = pt;
                keyCount++;
            }
        }

        if (keyCount != 1 || principalKeyType is null || !SymbolEqualityComparer.Default.Equals(principalKeyType, expectedPrincipalKeyType))
        {
            return false;
        }

        if (!TryMapColumnKind(principalKeyType, out _, out _, out string principalKeyTypeDisplay, out bool isComp, out bool pNullable) || !isComp || pNullable)
        {
            return false;
        }

        byte onDelete = 0;
        bool isOptional = false;
        for (int i = 0; i < fkAttr.NamedArguments.Length; i++)
        {
            KeyValuePair<string, TypedConstant> arg = fkAttr.NamedArguments[i];
            if (arg.Key == "OnDelete" && arg.Value.Value is byte b)
            {
                onDelete = b;
            }
            else if (arg.Key == "IsOptional" && arg.Value.Value is bool opt)
            {
                isOptional = opt;
            }
        }

        fkModel = new ForeignKeyModel(
            columnOrdinal,
            columnName,
            principalType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            principalTableName,
            Fnv1a32(principalTableName),
            principalKeyTypeDisplay,
            onDelete,
            isOptional,
            isNullableColumn,
            -1);
        return true;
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

    private static uint Fnv1a32(string text)
    {
        uint hash = 2166136261U;
        for (int i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 16777619U;
        }

        return hash;
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
