// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Text;

namespace Nalix.Database.Generators.Internal;

internal static class RowCodecEmitter
{
    public static void EmitWrite(StringBuilder sb, DatabaseSchemaGenerator.ColumnModel col)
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

    public static void EmitRead(StringBuilder sb, DatabaseSchemaGenerator.ColumnModel col)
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

    private static void EmitWriteValue(
        StringBuilder sb,
        DatabaseSchemaGenerator.ColumnModel col,
        string valueExpr,
        string indent)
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
            case DatabaseSchemaGenerator.ColumnKind.Single:
            case DatabaseSchemaGenerator.ColumnKind.Double:
                _ = sb.Append(indent).Append("writer.Write(").Append(valueExpr).AppendLine(");");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Decimal:
                _ = sb.Append(indent).Append("Span<int> decBits_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append(indent).Append("_ = decimal.GetBits(").Append(valueExpr).Append(", decBits_").Append(col.Ordinal).AppendLine(");");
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
                _ = sb.Append(indent).Append("    Span<byte> free_").Append(col.Ordinal).AppendLine(" = writer.FreeBuffer;");
                _ = sb.Append(indent).Append("    if (free_").Append(col.Ordinal).Append(".Length >= 4 + ")
                    .Append(valueExpr).AppendLine(".Length * 3)");
                _ = sb.Append(indent).AppendLine("    {");
                _ = sb.Append(indent).Append("        int strBytes_").Append(col.Ordinal).Append(" = Encoding.UTF8.GetBytes(")
                    .Append(valueExpr).Append(".AsSpan(), free_").Append(col.Ordinal).AppendLine(".Slice(4));");
                _ = sb.Append(indent).Append("        BinaryPrimitives.WriteInt32LittleEndian(free_").Append(col.Ordinal)
                    .Append(".Slice(0, 4), strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("        writer.Advance(4 + strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("    }");
                _ = sb.Append(indent).AppendLine("    else");
                _ = sb.Append(indent).AppendLine("    {");
                _ = sb.Append(indent).Append("        int strBytes_").Append(col.Ordinal)
                    .Append(" = Encoding.UTF8.GetByteCount(").Append(valueExpr).AppendLine(");");
                _ = sb.Append(indent).Append("        writer.Write(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("        writer.Expand(strBytes_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).Append("        _ = Encoding.UTF8.GetBytes(").Append(valueExpr)
                    .Append(".AsSpan(), writer.FreeBuffer.Slice(0, strBytes_").Append(col.Ordinal).AppendLine("));");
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
                _ = sb.Append(indent).Append("    writer.Write((ReadOnlySpan<byte>)").Append(valueExpr).AppendLine(".AsSpan());");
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

    private static void EmitReadValue(StringBuilder sb, DatabaseSchemaGenerator.ColumnModel col, string indent)
    {
        switch (col.Kind)
        {
            case DatabaseSchemaGenerator.ColumnKind.Boolean:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadBoolean();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Byte:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadByte();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.SByte:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadSByte();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Int16:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadInt16();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.UInt16:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadUInt16();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Int32:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadInt32();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.UInt32:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadUInt32();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Int64:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadInt64();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.UInt64:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadUInt64();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Single:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadSingle();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Double:
                _ = sb.Append(indent).Append("row.").Append(col.Name).AppendLine(" = reader.ReadDouble();");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Decimal:
                _ = sb.Append(indent).Append("Span<int> decRead_").Append(col.Ordinal).AppendLine(" = stackalloc int[4];");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[0] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[1] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[2] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("decRead_").Append(col.Ordinal).AppendLine("[3] = reader.ReadInt32();");
                _ = sb.Append(indent).Append("row.").Append(col.Name).Append(" = new decimal(decRead_").Append(col.Ordinal).AppendLine(");");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Guid:
                _ = sb.Append(indent)
                    .AppendLine("if (reader.BytesRemaining < 16) { throw new DatabaseCorruptionException(\"Truncated Guid column.\"); }");
                _ = sb.Append(indent).Append("row.").Append(col.Name)
                    .AppendLine(" = new Guid(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(16), 16));");
                _ = sb.Append(indent).AppendLine("reader.Advance(16);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.BlobId:
                _ = sb.Append(indent)
                    .AppendLine("if (reader.BytesRemaining < 32) { throw new DatabaseCorruptionException(\"Truncated BlobId column.\"); }");
                _ = sb.Append(indent).Append("row.").Append(col.Name)
                    .AppendLine(" = BlobId.FromBytes(System.Runtime.InteropServices.MemoryMarshal." +
                        "CreateReadOnlySpan(ref reader.GetSpanReference(32), 32));");
                _ = sb.Append(indent).AppendLine("reader.Advance(32);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Bytes32:
                _ = sb.Append(indent)
                    .AppendLine("if (reader.BytesRemaining < 32) { throw new DatabaseCorruptionException(\"Truncated Bytes32 column.\"); }");
                _ = sb.Append(indent).Append("row.").Append(col.Name)
                    .AppendLine(" = new Bytes32(System.Runtime.InteropServices.MemoryMarshal." +
                        "CreateReadOnlySpan(ref reader.GetSpanReference(32), 32));");
                _ = sb.Append(indent).AppendLine("reader.Advance(32);");
                break;
            case DatabaseSchemaGenerator.ColumnKind.String:
                _ = sb.Append(indent).Append("int strLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent)
                    .AppendLine("if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated string length.\"); }");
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
                _ = sb.Append(indent).Append("    if (reader.BytesRemaining < strLen_").Append(col.Ordinal)
                    .AppendLine(") { throw new DatabaseCorruptionException(\"Truncated string payload.\"); }");
                _ = sb.Append(indent).Append("    row.").Append(col.Name)
                    .Append(" = Encoding.UTF8.GetString(System.Runtime.InteropServices.MemoryMarshal." +
                        "CreateReadOnlySpan(ref reader.GetSpanReference(strLen_")
                    .Append(col.Ordinal).Append("), strLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent).Append("    reader.Advance(strLen_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case DatabaseSchemaGenerator.ColumnKind.Binary:
                _ = sb.Append(indent).Append("int binLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent)
                    .AppendLine("if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary length.\"); }");
                _ = sb.Append(indent).Append("if (binLen_").Append(col.Ordinal).AppendLine(" < 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).AppendLine(" = null!;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).Append(" = reader.ReadBytes(binLen_").Append(col.Ordinal).AppendLine(");");
                _ = sb.Append(indent)
                    .AppendLine("    if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary payload.\"); }");
                _ = sb.Append(indent).AppendLine("}");
                break;
            case DatabaseSchemaGenerator.ColumnKind.ReadOnlyBinary:
                _ = sb.Append(indent).Append("int romLen_").Append(col.Ordinal).AppendLine(" = reader.ReadInt32();");
                _ = sb.Append(indent)
                    .AppendLine("if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary length.\"); }");
                _ = sb.Append(indent).Append("if (romLen_").Append(col.Ordinal)
                    .AppendLine(" < 0) { throw new DatabaseCorruptionException(\"Invalid negative ReadOnlyMemory length.\"); }");
                _ = sb.Append(indent).Append("if (romLen_").Append(col.Ordinal).AppendLine(" == 0)");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name).AppendLine(" = global::System.ReadOnlyMemory<byte>.Empty;");
                _ = sb.Append(indent).AppendLine("}");
                _ = sb.Append(indent).AppendLine("else");
                _ = sb.Append(indent).AppendLine("{");
                _ = sb.Append(indent).Append("    row.").Append(col.Name)
                    .Append(" = new global::System.ReadOnlyMemory<byte>(reader.ReadBytes(romLen_").Append(col.Ordinal).AppendLine("));");
                _ = sb.Append(indent)
                    .AppendLine("    if (reader.IsFailed) { throw new DatabaseCorruptionException(\"Truncated binary payload.\"); }");
                _ = sb.Append(indent).AppendLine("}");
                break;
        }
    }
}
