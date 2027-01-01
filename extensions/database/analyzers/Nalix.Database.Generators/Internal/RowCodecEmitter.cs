// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using System.Text;

namespace Nalix.Database.Generators.Internal;

internal static class RowCodecEmitter
{
    public static void EmitWrite(StringBuilder sb, DatabaseSchemaGenerator.ColumnModel col)
        => EmitWriteColumn(sb, col, $"row.{SchemaModelHelpers.EscapeIdentifier(col.Name)}", "        ");

    public static void EmitRead(StringBuilder sb, DatabaseSchemaGenerator.ColumnModel col)
        => EmitReadColumn(sb, col, $"row.{SchemaModelHelpers.EscapeIdentifier(col.Name)}", "        ");

    public static void EmitWriteColumn(
        StringBuilder sb,
        DatabaseSchemaGenerator.ColumnModel col,
        string valueExpr,
        string indent,
        bool canonicalForHash = false)
    {
        if (col.IsNullable)
        {
            _ = sb.Append(indent).Append("if (!").Append(valueExpr).AppendLine(".HasValue)");
            _ = sb.Append(indent).AppendLine("{");
            _ = sb.Append(indent).AppendLine("    writer.Write((byte)0);");
            _ = sb.Append(indent).AppendLine("}");
            _ = sb.Append(indent).AppendLine("else");
            _ = sb.Append(indent).AppendLine("{");
            _ = sb.Append(indent).AppendLine("    writer.Write((byte)1);");
            EmitWriteValue(sb, col, $"{valueExpr}.Value", indent + "    ", canonicalForHash);
            _ = sb.Append(indent).AppendLine("}");
            return;
        }

        EmitWriteValue(sb, col, valueExpr, indent, canonicalForHash);
    }

    public static void EmitReadColumn(
        StringBuilder sb,
        DatabaseSchemaGenerator.ColumnModel col,
        string targetExpr,
        string indent)
    {
        if (col.IsNullable)
        {
            _ = sb.Append(indent).AppendLine("if (reader.ReadByte() == 0)");
            _ = sb.Append(indent).AppendLine("{");
            _ = sb.Append(indent).Append("    ").Append(targetExpr).AppendLine(" = null;");
            _ = sb.Append(indent).AppendLine("}");
            _ = sb.Append(indent).AppendLine("else");
            _ = sb.Append(indent).AppendLine("{");
            EmitReadValue(sb, col, targetExpr, indent + "    ");
            _ = sb.Append(indent).AppendLine("}");
            return;
        }

        EmitReadValue(sb, col, targetExpr, indent);
    }

    public static void EmitSerializedSizeBody(
        StringBuilder sb,
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        ImmutableArray<ushort> columnOrdinals,
        Func<int, DatabaseSchemaGenerator.ColumnModel, string> valueExprSelector,
        string indent)
    {
        int fixedSum = 0;
        for (int i = 0; i < columnOrdinals.Length; i++)
        {
            DatabaseSchemaGenerator.ColumnModel col = columns[columnOrdinals[i]];
            if (col.IsNullable)
            {
                fixedSum += 1;
            }
            else if (col.Kind is not DatabaseSchemaGenerator.ColumnKind.String
                and not DatabaseSchemaGenerator.ColumnKind.Binary
                and not DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary)
            {
                fixedSum += col.FixedSize;
            }
        }

        _ = sb.Append(indent).Append("int total = ").Append(fixedSum).AppendLine(";");
        for (int i = 0; i < columnOrdinals.Length; i++)
        {
            DatabaseSchemaGenerator.ColumnModel col = columns[columnOrdinals[i]];
            string expr = valueExprSelector(i, col);
            if (col.IsNullable)
            {
                _ = sb.Append(indent).Append("if (").Append(expr).Append(".HasValue) { total += ").Append(col.FixedSize).AppendLine("; }");
            }
            else if (col.Kind == DatabaseSchemaGenerator.ColumnKind.String)
            {
                _ = sb.Append(indent).Append("total += 4 + (").Append(expr)
                    .Append(" is null ? 0 : global::Nalix.Database.Abstractions.Serialization.ChangeBatchFormat.GetUtf8ByteCount(")
                    .Append(expr).AppendLine("));");
            }
            else if (col.Kind == DatabaseSchemaGenerator.ColumnKind.Binary)
            {
                _ = sb.Append(indent).Append("total += 4 + (").Append(expr).Append(" is null ? 0 : ").Append(expr).AppendLine(".Length);");
            }
            else if (col.Kind == DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary)
            {
                _ = sb.Append(indent).Append("total += 4 + ").Append(expr).AppendLine(".Length;");
            }
        }

        _ = sb.Append(indent).AppendLine("return total;");
    }

    public static void EmitKeyCodecHelperClass(
        StringBuilder sb,
        string className,
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        ImmutableArray<ushort> columnOrdinals,
        bool allowCanonicalHash = false)
    {
        string keyTypeExpr = BuildIndexKeyTypeExpr(columns, columnOrdinals);
        bool isTuple = columnOrdinals.Length > 1;
        bool needsCanonicalHash = allowCanonicalHash && isTuple && NeedsCanonicalHash(columns, columnOrdinals);

        _ = sb.Append("    private static class ").AppendLine(className);
        _ = sb.AppendLine("    {");
        _ = sb.Append("        public static readonly global::Nalix.Database.Abstractions.Schema.KeyCodec<")
            .Append(keyTypeExpr).Append("> Instance = new(GetSize, Write, Read")
            .Append(needsCanonicalHash ? ", WriteCanonicalHash" : string.Empty)
            .AppendLine(");");
        _ = sb.AppendLine();

        // GetSize
        _ = sb.Append("        private static int GetSize(in ").Append(keyTypeExpr).AppendLine(" key)");
        _ = sb.AppendLine("        {");
        EmitSerializedSizeBody(
            sb,
            columns,
            columnOrdinals,
            isTuple
                ? static (idx, _) => $"key.Item{idx + 1}"
                : static (_, _) => "key",
            "            ");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine();

        // Write
        _ = sb.Append("        private static void Write(ref global::Nalix.Environment.Memory.DataWriter writer, in ")
            .Append(keyTypeExpr).AppendLine(" key)");
        _ = sb.AppendLine("        {");
        for (int i = 0; i < columnOrdinals.Length; i++)
        {
            DatabaseSchemaGenerator.ColumnModel col = columns[columnOrdinals[i]];
            string expr = isTuple ? $"key.Item{i + 1}" : "key";
            EmitWriteColumn(sb, col, expr, "            ");
        }

        _ = sb.AppendLine("        }");
        _ = sb.AppendLine();

        if (needsCanonicalHash)
        {
            _ = sb.Append("        private static void WriteCanonicalHash(ref global::Nalix.Environment.Memory.DataWriter writer, in ")
                .Append(keyTypeExpr).AppendLine(" key)");
            _ = sb.AppendLine("        {");
            for (int i = 0; i < columnOrdinals.Length; i++)
            {
                DatabaseSchemaGenerator.ColumnModel col = columns[columnOrdinals[i]];
                string expr = isTuple ? $"key.Item{i + 1}" : "key";
                EmitWriteColumn(sb, col, expr, "            ", canonicalForHash: true);
            }

            _ = sb.AppendLine("        }");
            _ = sb.AppendLine();
        }

        // Read
        _ = sb.Append("        private static ").Append(keyTypeExpr)
            .AppendLine(" Read(ref global::Nalix.Environment.Memory.DataReader reader)");
        _ = sb.AppendLine("        {");
        if (!isTuple)
        {
            DatabaseSchemaGenerator.ColumnModel col = columns[columnOrdinals[0]];
            _ = sb.Append("            ").Append(col.TypeDisplayName).AppendLine(" val = default!;");
            EmitReadColumn(sb, col, "val", "            ");
            _ = sb.AppendLine("            return val;");
        }
        else
        {
            for (int i = 0; i < columnOrdinals.Length; i++)
            {
                DatabaseSchemaGenerator.ColumnModel col = columns[columnOrdinals[i]];
                _ = sb.Append("            ").Append(col.TypeDisplayName).Append(" v_").Append(i).AppendLine(" = default!;");
                EmitReadColumn(sb, col, $"v_{i}", "            ");
            }

            _ = sb.Append("            return (");
            for (int i = 0; i < columnOrdinals.Length; i++)
            {
                if (i > 0)
                {
                    _ = sb.Append(", ");
                }

                _ = sb.Append("v_").Append(i);
            }

            _ = sb.AppendLine(");");
        }

        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();
    }

    public static string BuildIndexKeyTypeExpr(
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        ImmutableArray<ushort> columnOrdinals)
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

    public static string BuildIndexSelectorExpr(
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        ImmutableArray<ushort> columnOrdinals)
    {
        if (columnOrdinals.Length == 1)
        {
            return $"r.{SchemaModelHelpers.EscapeIdentifier(columns[columnOrdinals[0]].Name)}";
        }

        StringBuilder sb = new("(");
        for (int i = 0; i < columnOrdinals.Length; i++)
        {
            if (i > 0)
            {
                _ = sb.Append(", ");
            }

            _ = sb.Append("r.").Append(SchemaModelHelpers.EscapeIdentifier(columns[columnOrdinals[i]].Name));
        }

        _ = sb.Append(')');
        return sb.ToString();
    }

    public static bool HasCompositeBinaryElement(
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        DatabaseSchemaGenerator.IndexModel idx)
    {
        if (idx.IsOrdered || idx.ColumnOrdinals.Length <= 1)
        {
            return false;
        }

        for (int i = 0; i < idx.ColumnOrdinals.Length; i++)
        {
            DatabaseSchemaGenerator.ColumnKind kind = columns[idx.ColumnOrdinals[i]].Kind;
            if (kind is DatabaseSchemaGenerator.ColumnKind.Binary or DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary)
            {
                return true;
            }
        }

        return false;
    }

    public static void EmitCompositeBinaryComparer(
        StringBuilder sb,
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        DatabaseSchemaGenerator.IndexModel idx)
    {
        string keyTypeExpr = BuildIndexKeyTypeExpr(columns, idx.ColumnOrdinals);
        string className = $"IndexComparer_{idx.IndexOrdinal}";
        _ = sb.Append("    private sealed class ").Append(className)
            .Append(" : global::System.Collections.Generic.IEqualityComparer<").Append(keyTypeExpr).AppendLine(">");
        _ = sb.AppendLine("    {");
        _ = sb.Append("        public static readonly ").Append(className).AppendLine(" Instance = new();");
        _ = sb.Append("        public bool Equals(").Append(keyTypeExpr).Append(" x, ").Append(keyTypeExpr).AppendLine(" y)");
        _ = sb.Append("            => ");

        for (int i = 0; i < idx.ColumnOrdinals.Length; i++)
        {
            if (i > 0)
            {
                _ = sb.Append(" && ");
            }

            int n = i + 1;
            DatabaseSchemaGenerator.ColumnModel col = columns[idx.ColumnOrdinals[i]];
            switch (col.Kind)
            {
                case DatabaseSchemaGenerator.ColumnKind.Binary:
                    _ = sb.Append("(global::System.Object.ReferenceEquals(x.Item").Append(n).Append(", y.Item").Append(n)
                        .Append(") || (x.Item").Append(n).Append(" is not null && y.Item").Append(n)
                        .Append(" is not null && global::System.MemoryExtensions.SequenceEqual(global::System.MemoryExtensions.AsSpan(x.Item")
                        .Append(n).Append("), y.Item").Append(n).Append(")))");
                    break;
                case DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary:
                    _ = sb.Append("global::System.MemoryExtensions.SequenceEqual(x.Item").Append(n)
                        .Append(".Span, y.Item").Append(n).Append(".Span)");
                    break;
                case DatabaseSchemaGenerator.ColumnKind.String:
                    _ = sb.Append("string.Equals(x.Item").Append(n).Append(", y.Item").Append(n)
                        .Append(", global::System.StringComparison.Ordinal)");
                    break;
                default:
                    _ = sb.Append("global::System.Collections.Generic.EqualityComparer<").Append(col.TypeDisplayName)
                        .Append(">.Default.Equals(x.Item").Append(n).Append(", y.Item").Append(n).Append(')');
                    break;
            }
        }

        _ = sb.AppendLine(";");
        _ = sb.Append("        public int GetHashCode(").Append(keyTypeExpr).AppendLine(" obj)");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            global::System.HashCode hc = default;");
        for (int i = 0; i < idx.ColumnOrdinals.Length; i++)
        {
            int n = i + 1;
            DatabaseSchemaGenerator.ColumnModel col = columns[idx.ColumnOrdinals[i]];
            switch (col.Kind)
            {
                case DatabaseSchemaGenerator.ColumnKind.Binary:
                    _ = sb.Append("            hc.Add(obj.Item").Append(n).Append(" is null || obj.Item").Append(n)
                        .Append(".Length == 0 ? 0 : unchecked((int)global::Nalix.Environment.Hashing.XxHash32.Compute(obj.Item")
                        .Append(n).AppendLine(")));");
                    break;
                case DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary:
                    _ = sb.Append("            hc.Add(obj.Item").Append(n)
                        .Append(".IsEmpty ? 0 : unchecked((int)global::Nalix.Environment.Hashing.XxHash32.Compute(obj.Item")
                        .Append(n).AppendLine(".Span)));");
                    break;
                case DatabaseSchemaGenerator.ColumnKind.String:
                    _ = sb.Append("            hc.Add(obj.Item").Append(n)
                        .Append(" is null ? 0 : global::System.StringComparer.Ordinal.GetHashCode(obj.Item")
                        .Append(n).AppendLine("));");
                    break;
                default:
                    _ = sb.Append("            hc.Add(obj.Item").Append(n).AppendLine(");");
                    break;
            }
        }
        _ = sb.AppendLine("            return hc.ToHashCode();");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("    }");
        _ = sb.AppendLine();
    }

    public static string BuildOrderedCompositeComparisonExpr(
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        DatabaseSchemaGenerator.IndexModel idx)
    {
        if (!idx.IsOrdered || idx.ColumnOrdinals.Length <= 1)
        {
            return string.Empty;
        }

        bool hasString = false;
        for (int i = 0; i < idx.ColumnOrdinals.Length; i++)
        {
            if (columns[idx.ColumnOrdinals[i]].Kind == DatabaseSchemaGenerator.ColumnKind.String)
            {
                hasString = true;
                break;
            }
        }

        if (!hasString)
        {
            return string.Empty;
        }

        StringBuilder sb = new(", static (a, b) => { ");
        for (int i = 0; i < idx.ColumnOrdinals.Length; i++)
        {
            int itemNum = i + 1;
            DatabaseSchemaGenerator.ColumnModel col = columns[idx.ColumnOrdinals[i]];
            string cmpExpr = col.Kind == DatabaseSchemaGenerator.ColumnKind.String
                ? $"string.CompareOrdinal(a.Item{itemNum}, b.Item{itemNum})"
                : $"a.Item{itemNum}.CompareTo(b.Item{itemNum})";

            if (i + 1 < idx.ColumnOrdinals.Length)
            {
                _ = sb.Append("int c").Append(i).Append(" = ").Append(cmpExpr)
                    .Append("; if (c").Append(i).Append(" != 0) { return c").Append(i).Append("; } ");
            }
            else
            {
                _ = sb.Append("return ").Append(cmpExpr).Append("; ");
            }
        }

        _ = sb.Append('}');
        return sb.ToString();
    }

    public static string GetCompatibleReaderMethod(DatabaseSchemaGenerator.ColumnKind kind, bool isNullable)
    {
        if (isNullable)
        {
            return kind switch
            {
                DatabaseSchemaGenerator.ColumnKind.Boolean => "ReadNullableBooleanCompatible",
                DatabaseSchemaGenerator.ColumnKind.Byte => "ReadNullableByteCompatible",
                DatabaseSchemaGenerator.ColumnKind.SByte => "ReadNullableSByteCompatible",
                DatabaseSchemaGenerator.ColumnKind.Int16 => "ReadNullableInt16Compatible",
                DatabaseSchemaGenerator.ColumnKind.UInt16 => "ReadNullableUInt16Compatible",
                DatabaseSchemaGenerator.ColumnKind.Int32 => "ReadNullableInt32Compatible",
                DatabaseSchemaGenerator.ColumnKind.UInt32 => "ReadNullableUInt32Compatible",
                DatabaseSchemaGenerator.ColumnKind.Int64 => "ReadNullableInt64Compatible",
                DatabaseSchemaGenerator.ColumnKind.UInt64 => "ReadNullableUInt64Compatible",
                DatabaseSchemaGenerator.ColumnKind.Single => "ReadNullableSingleCompatible",
                DatabaseSchemaGenerator.ColumnKind.Double => "ReadNullableDoubleCompatible",
                DatabaseSchemaGenerator.ColumnKind.Decimal => "ReadNullableDecimalCompatible",
                DatabaseSchemaGenerator.ColumnKind.Guid => "ReadNullableGuidCompatible",
                DatabaseSchemaGenerator.ColumnKind.BlobId => "ReadNullableBlobIdCompatible",
                DatabaseSchemaGenerator.ColumnKind.Bytes32 => "ReadNullableBytes32Compatible",
                _ => "ReadNullableInt32Compatible"
            };
        }

        return kind switch
        {
            DatabaseSchemaGenerator.ColumnKind.Boolean => "ReadBooleanCompatible",
            DatabaseSchemaGenerator.ColumnKind.Byte => "ReadByteCompatible",
            DatabaseSchemaGenerator.ColumnKind.SByte => "ReadSByteCompatible",
            DatabaseSchemaGenerator.ColumnKind.Int16 => "ReadInt16Compatible",
            DatabaseSchemaGenerator.ColumnKind.UInt16 => "ReadUInt16Compatible",
            DatabaseSchemaGenerator.ColumnKind.Int32 => "ReadInt32Compatible",
            DatabaseSchemaGenerator.ColumnKind.UInt32 => "ReadUInt32Compatible",
            DatabaseSchemaGenerator.ColumnKind.Int64 => "ReadInt64Compatible",
            DatabaseSchemaGenerator.ColumnKind.UInt64 => "ReadUInt64Compatible",
            DatabaseSchemaGenerator.ColumnKind.Single => "ReadSingleCompatible",
            DatabaseSchemaGenerator.ColumnKind.Double => "ReadDoubleCompatible",
            DatabaseSchemaGenerator.ColumnKind.Decimal => "ReadDecimalCompatible",
            DatabaseSchemaGenerator.ColumnKind.Guid => "ReadGuidCompatible",
            DatabaseSchemaGenerator.ColumnKind.BlobId => "ReadBlobIdCompatible",
            DatabaseSchemaGenerator.ColumnKind.Bytes32 => "ReadBytes32Compatible",
            DatabaseSchemaGenerator.ColumnKind.String => "ReadStringCompatible",
            DatabaseSchemaGenerator.ColumnKind.Binary => "ReadByteArrayCompatible",
            DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary => "ReadMemoryCompatible",
            _ => "ReadInt32Compatible"
        };
    }

    private static bool NeedsCanonicalHash(
        ImmutableArray<DatabaseSchemaGenerator.ColumnModel> columns,
        ImmutableArray<ushort> columnOrdinals)
    {
        for (int i = 0; i < columnOrdinals.Length; i++)
        {
            DatabaseSchemaGenerator.ColumnKind kind = columns[columnOrdinals[i]].Kind;
            if (kind is DatabaseSchemaGenerator.ColumnKind.Single
                or DatabaseSchemaGenerator.ColumnKind.Double
                or DatabaseSchemaGenerator.ColumnKind.Decimal)
            {
                return true;
            }
        }

        return false;
    }

    private static void EmitWriteValue(
        StringBuilder sb,
        DatabaseSchemaGenerator.ColumnModel col,
        string valueExpr,
        string indent,
        bool canonicalForHash = false)
    {
        switch (col.Kind)
        {
            case DatabaseSchemaGenerator.ColumnKind.Boolean:
            case DatabaseSchemaGenerator.ColumnKind.Byte:
            case DatabaseSchemaGenerator.ColumnKind.SByte:
            case DatabaseSchemaGenerator.ColumnKind.Int16:
            case DatabaseSchemaGenerator.ColumnKind.UInt16:
            case DatabaseSchemaGenerator.ColumnKind.Int32:
            case DatabaseSchemaGenerator.ColumnKind.UInt32:
            case DatabaseSchemaGenerator.ColumnKind.Int64:
            case DatabaseSchemaGenerator.ColumnKind.UInt64:
                _ = sb.Append(indent).Append("writer.Write(").Append(valueExpr).AppendLine(");");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Single:
                if (canonicalForHash)
                {
                    _ = sb.Append(indent).Append("float normF_").Append(col.Ordinal).Append(" = ").Append(valueExpr).AppendLine(";");
                    _ = sb.Append(indent).Append("writer.Write(float.IsNaN(normF_").Append(col.Ordinal)
                        .Append(") ? float.NaN : (normF_").Append(col.Ordinal).Append(" == 0.0f ? 0.0f : normF_")
                        .Append(col.Ordinal).AppendLine("));");
                }
                else
                {
                    _ = sb.Append(indent).Append("writer.Write(").Append(valueExpr).AppendLine(");");
                }

                break;
            case DatabaseSchemaGenerator.ColumnKind.Double:
                if (canonicalForHash)
                {
                    _ = sb.Append(indent).Append("double normD_").Append(col.Ordinal).Append(" = ").Append(valueExpr).AppendLine(";");
                    _ = sb.Append(indent).Append("writer.Write(double.IsNaN(normD_").Append(col.Ordinal)
                        .Append(") ? double.NaN : (normD_").Append(col.Ordinal).Append(" == 0.0 ? 0.0 : normD_")
                        .Append(col.Ordinal).AppendLine("));");
                }
                else
                {
                    _ = sb.Append(indent).Append("writer.Write(").Append(valueExpr).AppendLine(");");
                }

                break;
            case DatabaseSchemaGenerator.ColumnKind.Decimal:
                if (canonicalForHash)
                {
                    _ = sb.Append(indent).Append("decimal normDec_").Append(col.Ordinal).Append(" = ").Append(valueExpr).AppendLine(";");
                    _ = sb.Append(indent).Append("normDec_").Append(col.Ordinal).Append(" = normDec_").Append(col.Ordinal)
                        .Append(" == 0m ? 0m : normDec_").Append(col.Ordinal).AppendLine(" / 1.000000000000000000000000000000000m;");
                    _ = sb.Append(indent).Append("global::System.Span<int> decBits_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                    _ = sb.Append(indent).Append("_ = decimal.GetBits(normDec_").Append(col.Ordinal).Append(", decBits_").Append(col.Ordinal).AppendLine(");");
                }
                else
                {
                    _ = sb.Append(indent).Append("global::System.Span<int> decBits_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                    _ = sb.Append(indent).Append("_ = decimal.GetBits(").Append(valueExpr).Append(", decBits_").Append(col.Ordinal).AppendLine(");");
                }

                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[0]);");
                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[1]);");
                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[2]);");
                _ = sb.Append(indent).Append("writer.Write(decBits_").Append(col.Ordinal).AppendLine("[3]);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Guid:
                _ = sb.Append(indent).AppendLine("writer.Expand(16);");
                _ = sb.Append(indent).Append("_ = ").Append(valueExpr).AppendLine(".TryWriteBytes(writer.FreeBuffer.Slice(0, 16));");
                _ = sb.Append(indent).AppendLine("writer.Advance(16);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.BlobId:
                _ = sb.Append(indent).AppendLine("writer.Expand(32);");
                _ = sb.Append(indent).Append(valueExpr).AppendLine(".WriteBytes(writer.FreeBuffer.Slice(0, 32));");
                _ = sb.Append(indent).AppendLine("writer.Advance(32);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Bytes32:
                _ = sb.Append(indent).AppendLine("writer.Expand(32);");
                _ = sb.Append(indent).Append(valueExpr).AppendLine(".WriteTo(writer.FreeBuffer.Slice(0, 32));");
                _ = sb.Append(indent).AppendLine("writer.Advance(32);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.String:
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
                _ = sb.Append(indent).Append("    global::System.Span<byte> free_").Append(col.Ordinal).AppendLine(" = writer.FreeBuffer;");
                _ = sb.Append(indent).Append("    if (free_").Append(col.Ordinal).Append(".Length >= 4L + ((long)")
                    .Append(valueExpr).AppendLine(".Length * 3L))");
                _ = sb.Append(indent).AppendLine("    {");
                _ = sb.Append(indent).Append("        int strBytes_").Append(col.Ordinal)
                    .Append(" = global::Nalix.Database.Abstractions.Serialization.ChangeBatchFormat.EncodeUtf8(global::System.MemoryExtensions.AsSpan(")
                    .Append(valueExpr).Append("), free_").Append(col.Ordinal).AppendLine(".Slice(4));");
                _ = sb.Append(indent).Append("        global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(free_")
                    .Append(col.Ordinal).Append(".Slice(0, 4), strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("        writer.Advance(4 + strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("    }");
                _ = sb.Append(indent).AppendLine("    else");
                _ = sb.Append(indent).AppendLine("    {");
                _ = sb.Append(indent).Append("        int strBytes_").Append(col.Ordinal)
                    .Append(" = global::Nalix.Database.Abstractions.Serialization.ChangeBatchFormat.GetUtf8ByteCount(").Append(valueExpr).AppendLine(");");
                _ = sb.Append(indent).Append("        writer.Write(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("        writer.Expand(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("        _ = global::Nalix.Database.Abstractions.Serialization.ChangeBatchFormat.EncodeUtf8(global::System.MemoryExtensions.AsSpan(")
                    .Append(valueExpr).Append("), writer.FreeBuffer.Slice(0, strBytes_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent).Append("        writer.Advance(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("    }");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Binary:
                _ = sb.Append(indent).Append("if (").Append(valueExpr).AppendLine(" is null)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).AppendLine("    writer.Write(-1);");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    writer.Write(").Append(valueExpr).AppendLine(".Length);");
                _ = sb.Append(indent).Append("    writer.Write((global::System.ReadOnlySpan<byte>)global::System.MemoryExtensions.AsSpan(")
                    .Append(valueExpr).AppendLine("));");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary:
                _ = sb.Append(indent).Append("writer.Write(").Append(valueExpr).AppendLine(".Length);");
                _ = sb.Append(indent).Append("if (!").Append(valueExpr).AppendLine(".IsEmpty)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    writer.Write(").Append(valueExpr).AppendLine(".Span);");
                _ = sb.Append(indent).AppendLine("}");
                break;
        }
    }

    private static void EmitReadValue(StringBuilder sb, DatabaseSchemaGenerator.ColumnModel col, string targetExpr, string indent)
    {
        switch (col.Kind)
        {
            case DatabaseSchemaGenerator.ColumnKind.Boolean:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadBoolean();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Byte:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadByte();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.SByte:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadSByte();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Int16:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadInt16();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.UInt16:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadUInt16();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Int32:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadInt32();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.UInt32:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadUInt32();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Int64:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadInt64();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.UInt64:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadUInt64();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Single:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadSingle();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Double:
                _ = sb.Append(indent).Append(targetExpr).AppendLine(" = reader.ReadDouble();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Decimal:
                _ = sb.Append(indent).Append(targetExpr)
                    .AppendLine(" = global::Nalix.Database.Abstractions.Serialization.ChangeBatchFormat.ReadValidatedDecimal(ref reader);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Guid:
                _ = sb.Append(indent)
                    .AppendLine("if (reader.BytesRemaining < 16) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Truncated Guid column.\"); }");
                _ = sb.Append(indent).Append(targetExpr)
                    .AppendLine(" = new global::System.Guid(global::System.Runtime.InteropServices.MemoryMarshal." +
                        "CreateReadOnlySpan(ref reader.GetSpanReference(16), 16));");
                _ = sb.Append(indent).AppendLine("reader.Advance(16);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.BlobId:
                _ = sb.Append(indent)
                    .AppendLine("if (reader.BytesRemaining < 32) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Truncated BlobId column.\"); }");
                _ = sb.Append(indent).Append(targetExpr)
                    .AppendLine(" = global::Nalix.Database.Abstractions.Primitives.BlobId.FromBytes(" +
                        "global::System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(32), 32));");
                _ = sb.Append(indent).AppendLine("reader.Advance(32);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Bytes32:
                _ = sb.Append(indent)
                    .AppendLine("if (reader.BytesRemaining < 32) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Truncated Bytes32 column.\"); }");
                _ = sb.Append(indent).Append(targetExpr)
                    .AppendLine(" = new global::Nalix.Abstractions.Primitives.Bytes32(" +
                        "global::System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(32), 32));");
                _ = sb.Append(indent).AppendLine("reader.Advance(32);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.String:
                _ = sb.Append(indent).Append("int strLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent)
                    .AppendLine("if (reader.IsFailed) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Truncated string length.\"); }");
                _ = sb.Append(indent).Append("if (strLen_").Append(col.Ordinal)
                    .AppendLine(" < -1) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Invalid negative string length.\"); }");
                _ = sb.Append(indent).Append("if (strLen_").Append(col.Ordinal).AppendLine(" == -1)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    ").Append(targetExpr).AppendLine(" = null!;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).Append("else if (strLen_").Append(col.Ordinal).AppendLine(" == 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    ").Append(targetExpr).AppendLine(" = string.Empty;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    if (reader.BytesRemaining < strLen_").Append(col.Ordinal)
                    .AppendLine(") { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Truncated string payload.\"); }");
                _ = sb.Append(indent).Append("    ").Append(targetExpr)
                    .Append(" = global::Nalix.Database.Abstractions.Serialization.ChangeBatchFormat.DecodeUtf8String(global::System.Runtime.InteropServices.MemoryMarshal." +
                        "CreateReadOnlySpan(ref reader.GetSpanReference(strLen_")
                    .Append(col.Ordinal).Append("), strLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent).Append("    reader.Advance(strLen_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Binary:
                _ = sb.Append(indent).Append("int binLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent)
                    .AppendLine("if (reader.IsFailed) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Truncated binary length.\"); }");
                _ = sb.Append(indent).Append("if (binLen_").Append(col.Ordinal)
                    .AppendLine(" < -1) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Invalid negative binary length.\"); }");
                _ = sb.Append(indent).Append("if (binLen_").Append(col.Ordinal).AppendLine(" == -1)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    ").Append(targetExpr).AppendLine(" = null!;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    ").Append(targetExpr)
                    .Append(" = global::Nalix.Database.Abstractions.Serialization.ChangeBatchFormat.ReadRawBytes(ref reader, binLen_")
                    .Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary:
                _ = sb.Append(indent).Append("int romLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent)
                    .AppendLine("if (reader.IsFailed) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Truncated binary length.\"); }");
                _ = sb.Append(indent).Append("if (romLen_").Append(col.Ordinal)
                    .AppendLine(" < 0) { throw new global::Nalix.Database.Abstractions." +
                        "Exceptions.DatabaseCorruptionException(\"Invalid negative ReadOnlyMemory length.\"); }");
                _ = sb.Append(indent).Append("if (romLen_").Append(col.Ordinal).AppendLine(" == 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    ").Append(targetExpr).AppendLine(" = global::System.ReadOnlyMemory<byte>.Empty;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    ").Append(targetExpr)
                    .Append(" = new global::System.ReadOnlyMemory<byte>(global::Nalix.Database.Abstractions.Serialization." +
                        "ChangeBatchFormat.ReadRawBytes(ref reader, romLen_")
                    .Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent).AppendLine("}");
                break;
        }
    }
}
