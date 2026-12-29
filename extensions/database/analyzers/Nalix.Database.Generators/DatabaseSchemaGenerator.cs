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
        Binary = 15
    }

    public readonly struct ColumnModel : IEquatable<ColumnModel>
    {
        public ushort Ordinal { get; }
        public string Name { get; }
        public string TypeDisplayName { get; }
        public ColumnKind Kind { get; }
        public int FixedOffset { get; }
        public int FixedSize { get; }
        public bool IsKey { get; }
        public bool IsAutoIncrement { get; }

        public ColumnModel(
            ushort ordinal,
            string name,
            string typeDisplayName,
            ColumnKind kind,
            int fixedOffset,
            int fixedSize,
            bool isKey,
            bool isAutoIncrement)
        {
            this.Ordinal = ordinal;
            this.Name = name;
            this.TypeDisplayName = typeDisplayName;
            this.Kind = kind;
            this.FixedOffset = fixedOffset;
            this.FixedSize = fixedSize;
            this.IsKey = isKey;
            this.IsAutoIncrement = isAutoIncrement;
        }

        public bool Equals(ColumnModel other)
            => this.Ordinal == other.Ordinal &&
               this.Name == other.Name &&
               this.TypeDisplayName == other.TypeDisplayName &&
               this.Kind == other.Kind &&
               this.FixedOffset == other.FixedOffset &&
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
                hash = (hash * 397) ^ this.FixedOffset;
                hash = (hash * 397) ^ (this.IsKey ? 1 : 0);
                return hash;
            }
        }
    }

    public readonly struct IndexModel : IEquatable<IndexModel>
    {
        public uint Id { get; }
        public string Name { get; }
        public ushort ColumnOrdinal { get; }
        public bool IsUnique { get; }

        public IndexModel(uint id, string name, ushort columnOrdinal, bool isUnique)
        {
            this.Id = id;
            this.Name = name;
            this.ColumnOrdinal = columnOrdinal;
            this.IsUnique = isUnique;
        }

        public bool Equals(IndexModel other)
            => this.Id == other.Id &&
               this.Name == other.Name &&
               this.ColumnOrdinal == other.ColumnOrdinal &&
               this.IsUnique == other.IsUnique;

        public override bool Equals(object? obj) => obj is IndexModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)this.Id;
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.Name);
                hash = (hash * 397) ^ this.ColumnOrdinal;
                hash = (hash * 397) ^ (this.IsUnique ? 1 : 0);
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
        public bool IsPublic { get; }
        public bool IsEphemeral { get; }
        public int CachePolicy { get; }
        public int FixedRowSize { get; }
        public int KeyColumnOrdinal { get; }
        public ImmutableArray<ColumnModel> Columns { get; }
        public ImmutableArray<IndexModel> Indexes { get; }

        public TableDeclarationModel(
            string namespaceName,
            string typeName,
            string accessibilityKeyword,
            string tableName,
            uint tableId,
            bool isPublic,
            bool isEphemeral,
            int cachePolicy,
            int fixedRowSize,
            int keyColumnOrdinal,
            ImmutableArray<ColumnModel> columns,
            ImmutableArray<IndexModel> indexes)
        {
            this.NamespaceName = namespaceName;
            this.TypeName = typeName;
            this.AccessibilityKeyword = accessibilityKeyword;
            this.TableName = tableName;
            this.TableId = tableId;
            this.IsPublic = isPublic;
            this.IsEphemeral = isEphemeral;
            this.CachePolicy = cachePolicy;
            this.FixedRowSize = fixedRowSize;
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
                this.IsPublic != other.IsPublic ||
                this.IsEphemeral != other.IsEphemeral ||
                this.CachePolicy != other.CachePolicy ||
                this.FixedRowSize != other.FixedRowSize ||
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
                transform: static (ctx, _) => EXTRACT_MODEL(ctx))
            .Where(static model => !string.IsNullOrEmpty(model.TypeName));

        context.RegisterSourceOutput(tables, static (spc, model) => EMIT_TABLE(spc, model));
    }

    private static TableDeclarationModel EXTRACT_MODEL(GeneratorAttributeSyntaxContext context)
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
        bool isPublic = false;
        bool isEphemeral = false;
        int cachePolicy = 0;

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
                else if (arg.Key == "IsPublic" && arg.Value.Value is bool pub)
                {
                    isPublic = pub;
                }
                else if (arg.Key == "IsEphemeral" && arg.Value.Value is bool eph)
                {
                    isEphemeral = eph;
                }
                else if (arg.Key == "CachePolicy" && arg.Value.Value is int cp)
                {
                    cachePolicy = cp;
                }
            }
        }

        ImmutableArray<ColumnModel>.Builder columnsBuilder = ImmutableArray.CreateBuilder<ColumnModel>();
        Dictionary<string, ushort> columnOrdinalByName = new(StringComparer.Ordinal);
        ImmutableArray<IndexModel>.Builder indexesBuilder = ImmutableArray.CreateBuilder<IndexModel>();

        int fixedOffset = 0;
        int keyColumnOrdinal = -1;
        int keyCount = 0;

        ImmutableArray<ISymbol> members = symbol.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (!TRY_GET_COLUMN_MEMBER(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

            if (!TRY_MAP_COLUMN_KIND(memberType, out ColumnKind kind, out int fixedSize, out string typeDisplay, out bool isComparable))
            {
                return default;
            }

            bool isKey = HAS_ATTRIBUTE(member, keyAttr);
            if (isKey)
            {
                if (!isComparable)
                {
                    return default;
                }

                keyColumnOrdinal = columnsBuilder.Count;
                keyCount++;
            }

            bool isAutoInc = autoIncAttr is not null && HAS_ATTRIBUTE(member, autoIncAttr);
            ushort ordinal = (ushort)columnsBuilder.Count;
            columnsBuilder.Add(new ColumnModel(
                ordinal,
                member.Name,
                typeDisplay,
                kind,
                fixedOffset,
                fixedSize,
                isKey,
                isAutoInc));
            columnOrdinalByName[member.Name] = ordinal;
            fixedOffset += fixedSize;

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

                    string idxName = $"{tableName}_{member.Name}_idx";
                    bool isUnique = false;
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
                    }

                    indexesBuilder.Add(new IndexModel(FNV1A_32($"{tableName}:{idxName}"), idxName, ordinal, isUnique));
                }
            }
        }

        if (keyCount != 1 || keyColumnOrdinal < 0)
        {
            return default;
        }

        if (indexAttr is not null)
        {
            ImmutableArray<AttributeData> typeAttrs = symbol.GetAttributes();
            for (int i = 0; i < typeAttrs.Length; i++)
            {
                AttributeData idxAttr = typeAttrs[i];
                if (!SymbolEqualityComparer.Default.Equals(idxAttr.AttributeClass, indexAttr))
                {
                    continue;
                }

                if (idxAttr.ConstructorArguments.Length > 0 &&
                    idxAttr.ConstructorArguments[0].Value is string targetMember)
                {
                    if (!columnOrdinalByName.TryGetValue(targetMember, out ushort colOrdinal))
                    {
                        return default;
                    }

                    string idxName = $"{tableName}_{targetMember}_idx";
                    bool isUnique = false;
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
                    }

                    indexesBuilder.Add(new IndexModel(FNV1A_32($"{tableName}:{idxName}"), idxName, colOrdinal, isUnique));
                }
            }
        }

        int finalFixedSize = fixedOffset > 0 ? fixedOffset : 1;
        return new TableDeclarationModel(
            ns,
            symbol.Name,
            accessibility,
            tableName,
            FNV1A_32(tableName),
            isPublic,
            isEphemeral,
            cachePolicy,
            finalFixedSize,
            keyColumnOrdinal,
            columnsBuilder.ToImmutable(),
            indexesBuilder.ToImmutable());
    }

    private static void EMIT_TABLE(SourceProductionContext context, TableDeclarationModel model)
    {
        ColumnModel keyCol = model.Columns[model.KeyColumnOrdinal];
        StringBuilder sb = new(4096);
        _ = sb.AppendLine("// <auto-generated />");
        _ = sb.AppendLine("#pragma warning disable");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();
        _ = sb.AppendLine("using System;");
        _ = sb.AppendLine("using System.Buffers.Binary;");
        _ = sb.AppendLine("using System.Text;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Primitives;");
        _ = sb.AppendLine("using Nalix.Database.Abstractions.Schema;");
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
        _ = sb.Append("        \"").Append(ESCAPE(model.TableName)).AppendLine("\",");
        _ = sb.Append("        isPublic: ").Append(model.IsPublic ? "true" : "false").AppendLine(",");
        _ = sb.Append("        isEphemeral: ").Append(model.IsEphemeral ? "true" : "false").AppendLine(",");
        _ = sb.Append("        cachePolicy: (TableCachePolicy)").Append(model.CachePolicy).AppendLine(",");
        _ = sb.Append("        fixedRowSize: ").Append(model.FixedRowSize).AppendLine(",");
        _ = sb.Append("        keyColumnOrdinal: ").Append(model.KeyColumnOrdinal).AppendLine(",");
        _ = sb.AppendLine("        columns: new ColumnSchema[]");
        _ = sb.AppendLine("        {");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            ColumnModel col = model.Columns[i];
            _ = sb.Append("            new ColumnSchema(")
                .Append(col.Ordinal).Append(", ")
                .Append("\"").Append(ESCAPE(col.Name)).Append("\", ")
                .Append("ColumnDataType.").Append(col.Kind.ToString()).Append(", ")
                .Append(col.FixedOffset).Append(", ")
                .Append(col.FixedSize).Append(", ")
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
                .Append("\"").Append(ESCAPE(idx.Name)).Append("\", ")
                .Append(idx.ColumnOrdinal).Append(", ")
                .Append(idx.IsUnique ? "true" : "false")
                .Append(')')
                .AppendLine(i + 1 < model.Indexes.Length ? "," : string.Empty);
        }
        _ = sb.AppendLine("        });");
        _ = sb.AppendLine();

        _ = sb.AppendLine("    public static TableSchema Schema => s_tableSchema;");
        _ = sb.Append("    public static string TableName => \"").Append(ESCAPE(model.TableName)).AppendLine("\";");
        _ = sb.Append("    public static int FixedRowSize => ").Append(model.FixedRowSize).AppendLine(";");
        _ = sb.Append("    public static ").Append(keyCol.TypeDisplayName).Append(" GetKey(in ").Append(model.TypeName).Append(" row) => row.").Append(keyCol.Name).AppendLine(";");
        _ = sb.Append("    public static void SetKey(ref ").Append(model.TypeName).Append(" row, ").Append(keyCol.TypeDisplayName).Append(" key) => row.").Append(keyCol.Name).AppendLine(" = key;");
        _ = sb.AppendLine();

        // WriteFixed
        _ = sb.Append("    public static void WriteFixed(in ").Append(model.TypeName).AppendLine(" row, Span<byte> destination, IRowBlobWriter blobWriter)");
        _ = sb.AppendLine("    {");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            EMIT_WRITE_FIXED(sb, model.Columns[i]);
        }
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // ReadFixed
        _ = sb.Append("    public static ").Append(model.TypeName).AppendLine(" ReadFixed(ReadOnlySpan<byte> source, IRowBlobReader blobReader)");
        _ = sb.AppendLine("    {");
        _ = sb.Append("        ").Append(model.TypeName).AppendLine(" row = default;");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            EMIT_READ_FIXED(sb, model.Columns[i]);
        }
        _ = sb.AppendLine("        return row;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // GetWireByteCount
        _ = sb.Append("    public static int GetWireByteCount(in ").Append(model.TypeName).AppendLine(" row)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        int total = 0;");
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
            else
            {
                _ = sb.Append("        total += ").Append(col.FixedSize).AppendLine(";");
            }
        }
        _ = sb.AppendLine("        return total;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // SerializeWire
        _ = sb.Append("    public static int SerializeWire(in ").Append(model.TypeName).AppendLine(" row, Span<byte> destination)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        int offset = 0;");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            EMIT_SERIALIZE_WIRE(sb, model.Columns[i]);
        }
        _ = sb.AppendLine("        return offset;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();

        // DeserializeWire
        _ = sb.Append("    public static ").Append(model.TypeName).AppendLine(" DeserializeWire(ReadOnlySpan<byte> source, out int bytesRead)");
        _ = sb.AppendLine("    {");
        _ = sb.Append("        ").Append(model.TypeName).AppendLine(" row = default;");
        _ = sb.AppendLine("        int offset = 0;");
        for (int i = 0; i < model.Columns.Length; i++)
        {
            EMIT_DESERIALIZE_WIRE(sb, model.Columns[i]);
        }
        _ = sb.AppendLine("        bytesRead = offset;");
        _ = sb.AppendLine("        return row;");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine("}");

        string hintPrefix = string.IsNullOrEmpty(model.NamespaceName)
            ? model.TypeName
            : $"{model.NamespaceName}.{model.TypeName}";
        context.AddSource($"{hintPrefix}.TableRow.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EMIT_WRITE_FIXED(StringBuilder sb, ColumnModel col)
    {
        string off = col.FixedOffset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
                _ = sb.Append("        destination[").Append(off).Append("] = row.").Append(col.Name).AppendLine(" ? (byte)1 : (byte)0;");
                break;
            case ColumnKind.Byte:
                _ = sb.Append("        destination[").Append(off).Append("] = row.").Append(col.Name).AppendLine(";");
                break;
            case ColumnKind.SByte:
                _ = sb.Append("        destination[").Append(off).Append("] = unchecked((byte)row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Int16:
                _ = sb.Append("        BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(").Append(off).Append(", 2), row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.UInt16:
                _ = sb.Append("        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(").Append(off).Append(", 2), row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Int32:
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(off).Append(", 4), row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.UInt32:
                _ = sb.Append("        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(").Append(off).Append(", 4), row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Int64:
                _ = sb.Append("        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(").Append(off).Append(", 8), row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.UInt64:
                _ = sb.Append("        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(").Append(off).Append(", 8), row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Single:
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(off).Append(", 4), BitConverter.SingleToInt32Bits(row.").Append(col.Name).AppendLine("));");
                break;
            case ColumnKind.Double:
                _ = sb.Append("        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(").Append(off).Append(", 8), BitConverter.DoubleToInt64Bits(row.").Append(col.Name).AppendLine("));");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append("        Span<int> decBits_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append("        _ = decimal.GetBits(row.").Append(col.Name).Append(", decBits_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(off).Append(", 4), decBits_").Append(col.Ordinal).AppendLine("[0]);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(col.FixedOffset + 4).Append(", 4), decBits_").Append(col.Ordinal).AppendLine("[1]);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(col.FixedOffset + 8).Append(", 4), decBits_").Append(col.Ordinal).AppendLine("[2]);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(col.FixedOffset + 12).Append(", 4), decBits_").Append(col.Ordinal).AppendLine("[3]);");
                break;
            case ColumnKind.Guid:
                _ = sb.Append("        _ = row.").Append(col.Name).Append(".TryWriteBytes(destination.Slice(").Append(off).AppendLine(", 16));");
                break;
            case ColumnKind.String:
                _ = sb.Append("        BlobHandle handle_").Append(col.Ordinal).Append(" = blobWriter.WriteString(row.").Append(col.Name).AppendLine(");");
                _ = sb.Append("        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(").Append(off).Append(", 4), handle_").Append(col.Ordinal).AppendLine(".SegmentId);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(col.FixedOffset + 4).Append(", 4), handle_").Append(col.Ordinal).AppendLine(".Offset);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(col.FixedOffset + 8).Append(", 4), handle_").Append(col.Ordinal).AppendLine(".Length);");
                break;
            case ColumnKind.Binary:
                _ = sb.Append("        BlobHandle handle_").Append(col.Ordinal).Append(" = row.").Append(col.Name).Append(" is null ? BlobHandle.Empty : blobWriter.WriteBlob(row.").Append(col.Name).AppendLine(");");
                _ = sb.Append("        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(").Append(off).Append(", 4), handle_").Append(col.Ordinal).AppendLine(".SegmentId);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(col.FixedOffset + 4).Append(", 4), handle_").Append(col.Ordinal).AppendLine(".Offset);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(").Append(col.FixedOffset + 8).Append(", 4), handle_").Append(col.Ordinal).AppendLine(".Length);");
                break;
        }
    }

    private static void EMIT_READ_FIXED(StringBuilder sb, ColumnModel col)
    {
        string off = col.FixedOffset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
                _ = sb.Append("        row.").Append(col.Name).Append(" = source[").Append(off).AppendLine("] != 0;");
                break;
            case ColumnKind.Byte:
                _ = sb.Append("        row.").Append(col.Name).Append(" = source[").Append(off).AppendLine("];");
                break;
            case ColumnKind.SByte:
                _ = sb.Append("        row.").Append(col.Name).Append(" = unchecked((sbyte)source[").Append(off).AppendLine("]);");
                break;
            case ColumnKind.Int16:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(").Append(off).AppendLine(", 2));");
                break;
            case ColumnKind.UInt16:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(").Append(off).AppendLine(", 2));");
                break;
            case ColumnKind.Int32:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(off).AppendLine(", 4));");
                break;
            case ColumnKind.UInt32:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(").Append(off).AppendLine(", 4));");
                break;
            case ColumnKind.Int64:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(").Append(off).AppendLine(", 8));");
                break;
            case ColumnKind.UInt64:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(").Append(off).AppendLine(", 8));");
                break;
            case ColumnKind.Single:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(off).AppendLine(", 4)));");
                break;
            case ColumnKind.Double:
                _ = sb.Append("        row.").Append(col.Name).Append(" = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(source.Slice(").Append(off).AppendLine(", 8)));");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append("        Span<int> decBits_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append("        decBits_").Append(col.Ordinal).Append("[0] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(off).AppendLine(", 4));");
                _ = sb.Append("        decBits_").Append(col.Ordinal).Append("[1] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(col.FixedOffset + 4).AppendLine(", 4));");
                _ = sb.Append("        decBits_").Append(col.Ordinal).Append("[2] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(col.FixedOffset + 8).AppendLine(", 4));");
                _ = sb.Append("        decBits_").Append(col.Ordinal).Append("[3] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(col.FixedOffset + 12).AppendLine(", 4));");
                _ = sb.Append("        row.").Append(col.Name).Append(" = new decimal(decBits_").Append(col.Ordinal).AppendLine(");");
                break;
            case ColumnKind.Guid:
                _ = sb.Append("        row.").Append(col.Name).Append(" = new Guid(source.Slice(").Append(off).AppendLine(", 16));");
                break;
            case ColumnKind.String:
                _ = sb.Append("        BlobHandle handle_").Append(col.Ordinal).Append(" = new(BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(").Append(off).Append(", 4)), BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(col.FixedOffset + 4).Append(", 4)), BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(col.FixedOffset + 8).AppendLine(", 4)));");
                _ = sb.Append("        row.").Append(col.Name).Append(" = blobReader.ReadString(handle_").Append(col.Ordinal).AppendLine(");");
                break;
            case ColumnKind.Binary:
                _ = sb.Append("        BlobHandle handle_").Append(col.Ordinal).Append(" = new(BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(").Append(off).Append(", 4)), BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(col.FixedOffset + 4).Append(", 4)), BinaryPrimitives.ReadInt32LittleEndian(source.Slice(").Append(col.FixedOffset + 8).AppendLine(", 4)));");
                _ = sb.Append("        row.").Append(col.Name).Append(" = handle_").Append(col.Ordinal).Append(".IsEmpty ? Array.Empty<byte>() : blobReader.ReadBlob(handle_").Append(col.Ordinal).AppendLine(").ToArray();");
                break;
        }
    }

    private static void EMIT_SERIALIZE_WIRE(StringBuilder sb, ColumnModel col)
    {
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
                _ = sb.Append("        destination[offset++] = row.").Append(col.Name).AppendLine(" ? (byte)1 : (byte)0;");
                break;
            case ColumnKind.Byte:
                _ = sb.Append("        destination[offset++] = row.").Append(col.Name).AppendLine(";");
                break;
            case ColumnKind.SByte:
                _ = sb.Append("        destination[offset++] = unchecked((byte)row.").Append(col.Name).AppendLine(");");
                break;
            case ColumnKind.Int16:
                _ = sb.Append("        BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(offset, 2), row.").Append(col.Name).AppendLine(");");
                _ = sb.AppendLine("        offset += 2;");
                break;
            case ColumnKind.UInt16:
                _ = sb.Append("        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), row.").Append(col.Name).AppendLine(");");
                _ = sb.AppendLine("        offset += 2;");
                break;
            case ColumnKind.Int32:
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), row.").Append(col.Name).AppendLine(");");
                _ = sb.AppendLine("        offset += 4;");
                break;
            case ColumnKind.UInt32:
                _ = sb.Append("        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(offset, 4), row.").Append(col.Name).AppendLine(");");
                _ = sb.AppendLine("        offset += 4;");
                break;
            case ColumnKind.Int64:
                _ = sb.Append("        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), row.").Append(col.Name).AppendLine(");");
                _ = sb.AppendLine("        offset += 8;");
                break;
            case ColumnKind.UInt64:
                _ = sb.Append("        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(offset, 8), row.").Append(col.Name).AppendLine(");");
                _ = sb.AppendLine("        offset += 8;");
                break;
            case ColumnKind.Single:
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), BitConverter.SingleToInt32Bits(row.").Append(col.Name).AppendLine("));");
                _ = sb.AppendLine("        offset += 4;");
                break;
            case ColumnKind.Double:
                _ = sb.Append("        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), BitConverter.DoubleToInt64Bits(row.").Append(col.Name).AppendLine("));");
                _ = sb.AppendLine("        offset += 8;");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append("        Span<int> wireDec_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append("        _ = decimal.GetBits(row.").Append(col.Name).Append(", wireDec_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), wireDec_").Append(col.Ordinal).AppendLine("[0]);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 4, 4), wireDec_").Append(col.Ordinal).AppendLine("[1]);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 8, 4), wireDec_").Append(col.Ordinal).AppendLine("[2]);");
                _ = sb.Append("        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 12, 4), wireDec_").Append(col.Ordinal).AppendLine("[3]);");
                _ = sb.AppendLine("        offset += 16;");
                break;
            case ColumnKind.Guid:
                _ = sb.Append("        _ = row.").Append(col.Name).AppendLine(".TryWriteBytes(destination.Slice(offset, 16));");
                _ = sb.AppendLine("        offset += 16;");
                break;
            case ColumnKind.String:
                _ = sb.Append("        if (row.").Append(col.Name).AppendLine(" is null)");
                _ = sb.AppendLine("        {");
                _ = sb.AppendLine("            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), -1);");
                _ = sb.AppendLine("            offset += 4;");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            int strBytes_").Append(col.Ordinal).Append(" = Encoding.UTF8.GetBytes(row.").Append(col.Name).AppendLine(".AsSpan(), destination.Slice(offset + 4));");
                _ = sb.Append("            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("            offset += 4 + strBytes_").Append(col.Ordinal).AppendLine(";");
                _ = sb.AppendLine("        }");
                break;
            case ColumnKind.Binary:
                _ = sb.Append("        if (row.").Append(col.Name).AppendLine(" is null)");
                _ = sb.AppendLine("        {");
                _ = sb.AppendLine("            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), -1);");
                _ = sb.AppendLine("            offset += 4;");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            int binBytes_").Append(col.Ordinal).Append(" = row.").Append(col.Name).AppendLine(".Length;");
                _ = sb.Append("            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), binBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append("            row.").Append(col.Name).AppendLine(".AsSpan().CopyTo(destination.Slice(offset + 4));");
                _ = sb.Append("            offset += 4 + binBytes_").Append(col.Ordinal).AppendLine(";");
                _ = sb.AppendLine("        }");
                break;
        }
    }

    private static void EMIT_DESERIALIZE_WIRE(StringBuilder sb, ColumnModel col)
    {
        switch (col.Kind)
        {
            case ColumnKind.Boolean:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = source[offset++] != 0;");
                break;
            case ColumnKind.Byte:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = source[offset++];");
                break;
            case ColumnKind.SByte:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = unchecked((sbyte)source[offset++]);");
                break;
            case ColumnKind.Int16:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(offset, 2));");
                _ = sb.AppendLine("        offset += 2;");
                break;
            case ColumnKind.UInt16:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset, 2));");
                _ = sb.AppendLine("        offset += 2;");
                break;
            case ColumnKind.Int32:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4));");
                _ = sb.AppendLine("        offset += 4;");
                break;
            case ColumnKind.UInt32:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(offset, 4));");
                _ = sb.AppendLine("        offset += 4;");
                break;
            case ColumnKind.Int64:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(offset, 8));");
                _ = sb.AppendLine("        offset += 8;");
                break;
            case ColumnKind.UInt64:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset, 8));");
                _ = sb.AppendLine("        offset += 8;");
                break;
            case ColumnKind.Single:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4)));");
                _ = sb.AppendLine("        offset += 4;");
                break;
            case ColumnKind.Double:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(source.Slice(offset, 8)));");
                _ = sb.AppendLine("        offset += 8;");
                break;
            case ColumnKind.Decimal:
                _ = sb.Append("        Span<int> wireDecRead_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append("        wireDecRead_").Append(col.Ordinal).AppendLine("[0] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4));");
                _ = sb.Append("        wireDecRead_").Append(col.Ordinal).AppendLine("[1] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset + 4, 4));");
                _ = sb.Append("        wireDecRead_").Append(col.Ordinal).AppendLine("[2] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset + 8, 4));");
                _ = sb.Append("        wireDecRead_").Append(col.Ordinal).AppendLine("[3] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset + 12, 4));");
                _ = sb.Append("        row.").Append(col.Name).Append(" = new decimal(wireDecRead_").Append(col.Ordinal).AppendLine(");");
                _ = sb.AppendLine("        offset += 16;");
                break;
            case ColumnKind.Guid:
                _ = sb.Append("        row.").Append(col.Name).AppendLine(" = new Guid(source.Slice(offset, 16));");
                _ = sb.AppendLine("        offset += 16;");
                break;
            case ColumnKind.String:
                _ = sb.Append("        int strLen_").Append(col.Ordinal).AppendLine(" = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4));");
                _ = sb.AppendLine("        offset += 4;");
                _ = sb.Append("        if (strLen_").Append(col.Ordinal).AppendLine(" < 0)");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).AppendLine(" = string.Empty;");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).Append(" = Encoding.UTF8.GetString(source.Slice(offset, strLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append("            offset += strLen_").Append(col.Ordinal).AppendLine(";");
                _ = sb.AppendLine("        }");
                break;
            case ColumnKind.Binary:
                _ = sb.Append("        int binLen_").Append(col.Ordinal).AppendLine(" = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4));");
                _ = sb.AppendLine("        offset += 4;");
                _ = sb.Append("        if (binLen_").Append(col.Ordinal).AppendLine(" < 0)");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).AppendLine(" = Array.Empty<byte>();");
                _ = sb.AppendLine("        }");
                _ = sb.AppendLine("        else");
                _ = sb.AppendLine("        {");
                _ = sb.Append("            row.").Append(col.Name).Append(" = source.Slice(offset, binLen_").Append(col.Ordinal).AppendLine(").ToArray();");
                _ = sb.Append("            offset += binLen_").Append(col.Ordinal).AppendLine(";");
                _ = sb.AppendLine("        }");
                break;
        }
    }

    private static bool TRY_GET_COLUMN_MEMBER(ISymbol member, out ITypeSymbol? memberType)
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

    private static bool TRY_MAP_COLUMN_KIND(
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
                fixedSize = 12;
                typeDisplay = "string";
                isComparable = true;
                return true;
        }

        if (type is IArrayTypeSymbol arrayType &&
            arrayType.Rank == 1 &&
            arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            kind = ColumnKind.Binary;
            fixedSize = 12;
            typeDisplay = "byte[]";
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

    private static uint FNV1A_32(string text)
    {
        uint hash = 2166136261U;
        for (int i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 16777619U;
        }

        return hash;
    }

    private static string ESCAPE(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
