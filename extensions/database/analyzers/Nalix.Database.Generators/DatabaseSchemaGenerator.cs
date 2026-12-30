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

        public ColumnModel(
            ushort ordinal,
            string name,
            string typeDisplayName,
            ColumnKind kind,
            int fixedSize,
            bool isKey,
            bool isAutoIncrement)
        {
            this.Ordinal = ordinal;
            this.Name = name;
            this.TypeDisplayName = typeDisplayName;
            this.Kind = kind;
            this.FixedSize = fixedSize;
            this.IsKey = isKey;
            this.IsAutoIncrement = isAutoIncrement;
        }

        public bool Equals(ColumnModel other)
            => this.Ordinal == other.Ordinal &&
               this.Name == other.Name &&
               this.TypeDisplayName == other.TypeDisplayName &&
               this.Kind == other.Kind &&
               this.FixedSize == other.FixedSize &&
               this.IsKey == other.IsKey &&
               this.IsAutoIncrement == other.IsAutoIncrement;

        public override bool Equals(object? obj) => obj is ColumnModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.Ordinal.GetHashCode();
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.Name);
                hash = (hash * 397) ^ (int)this.Kind;
                hash = (hash * 397) ^ (this.IsKey ? 1 : 0);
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

        public TableDeclarationModel(
            string namespaceName,
            string typeName,
            string accessibilityKeyword,
            string tableName,
            uint tableId,
            bool isEphemeral,
            int keyColumnOrdinal,
            ImmutableArray<ColumnModel> columns,
            ImmutableArray<IndexModel> indexes)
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
                this.Indexes.Length != other.Indexes.Length)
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

            if (!TryMapColumnKind(memberType, out ColumnKind kind, out int fixedSize, out string typeDisplay, out bool isComparable))
            {
                return default;
            }

            bool isKey = HasAttribute(member, keyAttr);
            if (isKey)
            {
                if (!isComparable)
                {
                    return default;
                }

                keyColumnOrdinal = columnsBuilder.Count;
                keyCount++;
            }

            bool isAutoInc = autoIncAttr is not null && HasAttribute(member, autoIncAttr);
            ushort ordinal = (ushort)columnsBuilder.Count;
            columnsBuilder.Add(new ColumnModel(
                ordinal,
                member.Name,
                typeDisplay,
                kind,
                fixedSize,
                isKey,
                isAutoInc));
            columnOrdinalByName[member.Name] = ordinal;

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
                        isComparable,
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
                    if (currentCols[colOrdinal].Kind is ColumnKind.Binary or ColumnKind.ReadOnlyBinary)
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

        return new TableDeclarationModel(
            ns,
            symbol.Name,
            accessibility,
            tableName,
            Fnv1a32(tableName),
            isEphemeral,
            keyColumnOrdinal,
            columnsBuilder.ToImmutable(),
            indexesBuilder.ToImmutable());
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
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Exceptions;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Primitives;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Schema;");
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
                .Append(col.IsAutoIncrement ? "true" : "false")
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
        _ = sb.AppendLine("        });");
        _ = sb.AppendLine();

        _ = sb.AppendLine("    public static TableSchema Schema => s_tableSchema;");
        _ = sb.Append("    public static string TableName => \"").Append(Escape(model.TableName)).AppendLine("\";");
        _ = sb.Append("    public static ").Append(keyCol.TypeDisplayName).Append(" GetKey(in ").Append(model.TypeName).Append(" row) => row.").Append(keyCol.Name).AppendLine(";");
        _ = sb.Append("    public static void SetKey(ref ").Append(model.TypeName).Append(" row, ").Append(keyCol.TypeDisplayName).Append(" key) => row.").Append(keyCol.Name).AppendLine(" = key;");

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

        // GetSerializedSize
        _ = sb.Append("    public static int GetSerializedSize(in ").Append(model.TypeName).AppendLine(" row)");
        _ = sb.AppendLine("    {");
        int fixedSum = 0;
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            if (col.Kind is not ColumnKind.String and not ColumnKind.Binary and not ColumnKind.ReadOnlyBinary)
            {
                fixedSum += col.FixedSize;
            }
        }
        _ = sb.Append("        int total = ").Append(fixedSum).AppendLine(";");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            if (col.Kind == ColumnKind.String)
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
        _ = sb.AppendLine("}");

        string hintPrefix = string.IsNullOrEmpty(model.NamespaceName)
            ? model.TypeName
            : $"{model.NamespaceName}.{model.TypeName}";
        context.AddSource($"{hintPrefix}.TableRow.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitWrite(StringBuilder sb, ColumnModel col)
    {
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Byte:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.SByte:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Int16:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.UInt16:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Int32:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.UInt32:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Int64:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.UInt64:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Single:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Double:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append("        Span<int> decBits_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append("        _ = decimal.GetBits(row.").Append(col.Name).Append(", decBits_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("        writer.Write(decBits_").Append(col.Ordinal).AppendLine("[0]);");
                _ = sb.Append("        writer.Write(decBits_").Append(col.Ordinal).AppendLine("[1]);");
                _ = sb.Append("        writer.Write(decBits_").Append(col.Ordinal).AppendLine("[2]);");
                _ = sb.Append("        writer.Write(decBits_").Append(col.Ordinal).AppendLine("[3]);");
                break;
            case ColumnKind.Guid:
                _ = sb.AppendLine("        writer.Expand(16);");
                _ = sb.Append("        _ = row.").Append(col.Name).AppendLine(".TryWriteBytes(writer.FreeBuffer.Slice(0, 16));");
                _ = sb.AppendLine("        writer.Advance(16);");
                break;
            case ColumnKind.String:
                _ = sb.Append("        if (row.").Append(col.Name).AppendLine(" is null)");
                _ = sb.AppendLine("        {");
                _ = sb.AppendLine("            writer.Write(-1);");
                _ = sb.AppendLine("        }");
                _ = sb.Append("        else if (row.").Append(col.Name).AppendLine(".Length == 0)");
                _ = sb.AppendLine("        {");
                _ = sb.AppendLine("            writer.Write(0);");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            int strBytes_").Append(col.Ordinal).Append(" = Encoding.UTF8.GetByteCount(row.").Append(col.Name).AppendLine(");");
                _ = sb.Append("            writer.Write(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("            writer.Expand(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("            _ = Encoding.UTF8.GetBytes(row.").Append(col.Name).Append(".AsSpan(), writer.FreeBuffer.Slice(0, strBytes_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append("            writer.Advance(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.AppendLine("        }");
                break;
            case ColumnKind.Binary:
                _ = sb.Append("        if (row.").Append(col.Name).AppendLine(" is null)");
                _ = sb.AppendLine("        {");
                _ = sb.AppendLine("            writer.Write(-1);");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            writer.Write(row.").Append(col.Name).AppendLine(".Length);");
                _ = sb.Append("            writer.Write((ReadOnlySpan<byte>)row.").Append(col.Name).AppendLine(".AsSpan());");
                _ = sb.AppendLine("        }");
                break;
            case ColumnKind.ReadOnlyBinary:
                _ = sb.Append("        writer.Write(row.").Append(col.Name).AppendLine(".Length);");
                _ = sb.Append("        if (!row.").Append(col.Name).AppendLine(".IsEmpty)");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            writer.Write(row.").Append(col.Name).AppendLine(".Span);");
                _ = sb.AppendLine("        }");
                break;
        }
    }

    private static void EmitRead(StringBuilder sb, ColumnModel col)
    {
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadBoolean();");
                break;
            case ColumnKind.Byte:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadByte();");
                break;
            case ColumnKind.SByte:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadSByte();");
                break;
            case ColumnKind.Int16:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadInt16();");
                break;
            case ColumnKind.UInt16:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadUInt16();");
                break;
            case ColumnKind.Int32:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadInt32();");
                break;
            case ColumnKind.UInt32:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadUInt32();");
                break;
            case ColumnKind.Int64:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadInt64();");
                break;
            case ColumnKind.UInt64:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadUInt64();");
                break;
            case ColumnKind.Single:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadSingle();");
                break;
            case ColumnKind.Double:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = reader.ReadDouble();");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append("        Span<int> decRead_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append("        decRead_").Append(col.Ordinal).AppendLine("[0] = reader.ReadInt32();");
                _ = sb.Append("        decRead_").Append(col.Ordinal).AppendLine("[1] = reader.ReadInt32();");
                _ = sb.Append("        decRead_").Append(col.Ordinal).AppendLine("[2] = reader.ReadInt32();");
                _ = sb.Append("        decRead_").Append(col.Ordinal).AppendLine("[3] = reader.ReadInt32();");
                _ = sb.Append("        row.").Append(col.Name).Append(" = new decimal(decRead_").Append(col.Ordinal).AppendLine(");");
                break;
            case ColumnKind.Guid:
                _ = sb.Append("        if (reader.BytesRemaining < 16) { throw new DatabaseCorruptionException(\"Truncated Guid column.\"); }");
                _ = sb.AppendLine();
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = new Guid(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(16), 16));");
                _ = sb.AppendLine("        reader.Advance(16);");
                break;
            case ColumnKind.String:
                _ = sb.Append("        int strLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append("        if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated string length.\"); }").AppendLine();
                _ = sb.Append("        if (strLen_").Append(col.Ordinal).AppendLine(" < 0)");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).AppendLine(" = null!;");
                _ = sb.AppendLine("        }");
                _ = sb.Append("        else if (strLen_").Append(col.Ordinal).AppendLine(" == 0)");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).AppendLine(" = string.Empty;");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            if (reader.BytesRemaining < strLen_").Append(col.Ordinal).AppendLine(") { throw new DatabaseCorruptionException(\"Truncated string payload.\"); }");
                _ = sb.Append("            row.").Append(col.Name).Append(" = Encoding.UTF8.GetString(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(strLen_").Append(col.Ordinal).Append("), strLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append("            reader.Advance(strLen_").Append(col.Ordinal).AppendLine(");");
                _ = sb.AppendLine("        }");
                break;
            case ColumnKind.Binary:
                _ = sb.Append("        int binLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append("        if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary length.\"); }").AppendLine();
                _ = sb.Append("        if (binLen_").Append(col.Ordinal).AppendLine(" < 0)");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).AppendLine(" = null!;");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).Append(" = reader.ReadBytes(binLen_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("            if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary payload.\"); }").AppendLine();
                _ = sb.AppendLine("        }");
                break;
            case ColumnKind.ReadOnlyBinary:
                _ = sb.Append("        int romLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append("        if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary length.\"); }").AppendLine();
                _ = sb.Append("        if (romLen_").Append(col.Ordinal).AppendLine(" < 0) { throw new DatabaseCorruptionException(\"Invalid negative ReadOnlyMemory length.\"); }");
                _ = sb.Append("        if (romLen_").Append(col.Ordinal).AppendLine(" == 0)");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).AppendLine(" = global::System.ReadOnlyMemory<byte>.Empty;");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).Append(" = new global::System.ReadOnlyMemory<byte>(reader.ReadBytes(romLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append("            if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary payload.\"); }").AppendLine();
                _ = sb.AppendLine("        }");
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
        out bool isComparable)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                kind = ColumnKind.Boolean;
                fixedSize = 1;
                typeDisplay = "bool";
                isComparable = true;
                return true;
            case SpecialType.System_Byte:
                kind = ColumnKind.Byte;
                fixedSize = 1;
                typeDisplay = "byte";
                isComparable = true;
                return true;
            case SpecialType.System_SByte:
                kind = ColumnKind.SByte;
                fixedSize = 1;
                typeDisplay = "sbyte";
                isComparable = true;
                return true;
            case SpecialType.System_Int16:
                kind = ColumnKind.Int16;
                fixedSize = 2;
                typeDisplay = "short";
                isComparable = true;
                return true;
            case SpecialType.System_UInt16:
                kind = ColumnKind.UInt16;
                fixedSize = 2;
                typeDisplay = "ushort";
                isComparable = true;
                return true;
            case SpecialType.System_Int32:
                kind = ColumnKind.Int32;
                fixedSize = 4;
                typeDisplay = "int";
                isComparable = true;
                return true;
            case SpecialType.System_UInt32:
                kind = ColumnKind.UInt32;
                fixedSize = 4;
                typeDisplay = "uint";
                isComparable = true;
                return true;
            case SpecialType.System_Int64:
                kind = ColumnKind.Int64;
                fixedSize = 8;
                typeDisplay = "long";
                isComparable = true;
                return true;
            case SpecialType.System_UInt64:
                kind = ColumnKind.UInt64;
                fixedSize = 8;
                typeDisplay = "ulong";
                isComparable = true;
                return true;
            case SpecialType.System_Single:
                kind = ColumnKind.Single;
                fixedSize = 4;
                typeDisplay = "float";
                isComparable = true;
                return true;
            case SpecialType.System_Double:
                kind = ColumnKind.Double;
                fixedSize = 8;
                typeDisplay = "double";
                isComparable = true;
                return true;
            case SpecialType.System_Decimal:
                kind = ColumnKind.Decimal;
                fixedSize = 16;
                typeDisplay = "decimal";
                isComparable = true;
                return true;
            case SpecialType.System_String:
                kind = ColumnKind.String;
                fixedSize = 4;
                typeDisplay = "string";
                isComparable = true;
                return true;
        }

        if (type is IArrayTypeSymbol arrayType &&
            arrayType.Rank == 1 &&
            arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            kind = ColumnKind.Binary;
            fixedSize = 4;
            typeDisplay = "byte[]";
            isComparable = false;
            return true;
        }

        if (type is INamedTypeSymbol romType &&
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
            typeDisplay = "global::System.Guid";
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
