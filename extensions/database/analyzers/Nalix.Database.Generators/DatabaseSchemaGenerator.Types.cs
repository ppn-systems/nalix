// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;

namespace Nalix.Database.Generators;

public sealed partial class DatabaseSchemaGenerator
{
    internal enum ColumnKind : byte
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
        ReadOnlyBinary = 16,
        BlobId = 17,
        Bytes32 = 18
    }

    internal readonly struct ColumnModel : IEquatable<ColumnModel>
    {
        public ushort Ordinal { get; }
        public string Name { get; }
        public string TypeDisplayName { get; }
        public ColumnKind Kind { get; }
        public int FixedSize { get; }
        public bool IsKey { get; }
        public bool IsAutoIncrement { get; }
        public bool IsComparable { get; }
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
            bool isComparable,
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
            this.IsComparable = isComparable;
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
               this.IsComparable == other.IsComparable &&
               this.IsNullable == other.IsNullable &&
               this.DefaultLiteralExpr == other.DefaultLiteralExpr;

        public override bool Equals(object? obj) => obj is ColumnModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.Ordinal.GetHashCode();
                hash = (hash * 397) ^ (this.Name is null ? 0 : StringComparer.Ordinal.GetHashCode(this.Name));
                hash = (hash * 397) ^ (int)this.Kind;
                hash = (hash * 397) ^ (this.IsKey ? 1 : 0);
                hash = (hash * 397) ^ (this.IsComparable ? 1 : 0);
                hash = (hash * 397) ^ (this.IsNullable ? 1 : 0);
                return hash;
            }
        }
    }

    internal readonly struct IndexModel : IEquatable<IndexModel>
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
                this.ColumnOrdinals.IsDefault != other.ColumnOrdinals.IsDefault)
            {
                return false;
            }

            if (this.ColumnOrdinals.IsDefault)
            {
                return true;
            }

            if (this.ColumnOrdinals.Length != other.ColumnOrdinals.Length)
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
                hash = (hash * 397) ^ (this.Name is null ? 0 : StringComparer.Ordinal.GetHashCode(this.Name));
                hash = (hash * 397) ^ (this.IsUnique ? 1 : 0);
                hash = (hash * 397) ^ (this.IsOrdered ? 1 : 0);
                return hash;
            }
        }
    }

    internal readonly struct ForeignKeyModel : IEquatable<ForeignKeyModel>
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

    internal readonly struct TableDeclarationModel : IEquatable<TableDeclarationModel>
    {
        public string NamespaceName { get; }
        public string TypeName { get; }
        public string AccessibilityKeyword { get; }
        public string TableName { get; }
        public uint TableId { get; }
        public bool IsEphemeral { get; }
        public byte EvictionPolicyByte { get; }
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
            byte evictionPolicyByte,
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
            this.EvictionPolicyByte = evictionPolicyByte;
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
                this.EvictionPolicyByte != other.EvictionPolicyByte ||
                this.KeyColumnOrdinal != other.KeyColumnOrdinal ||
                this.Columns.IsDefault != other.Columns.IsDefault ||
                this.Indexes.IsDefault != other.Indexes.IsDefault ||
                this.ForeignKeys.IsDefault != other.ForeignKeys.IsDefault)
            {
                return false;
            }

            if (!this.Columns.IsDefault)
            {
                if (this.Columns.Length != other.Columns.Length)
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
            }

            if (!this.Indexes.IsDefault)
            {
                if (this.Indexes.Length != other.Indexes.Length)
                {
                    return false;
                }

                for (int i = 0; i < this.Indexes.Length; i++)
                {
                    if (!this.Indexes[i].Equals(other.Indexes[i]))
                    {
                        return false;
                    }
                }
            }

            if (!this.ForeignKeys.IsDefault)
            {
                if (this.ForeignKeys.Length != other.ForeignKeys.Length)
                {
                    return false;
                }

                for (int i = 0; i < this.ForeignKeys.Length; i++)
                {
                    if (!this.ForeignKeys[i].Equals(other.ForeignKeys[i]))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is TableDeclarationModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.NamespaceName is null ? 0 : StringComparer.Ordinal.GetHashCode(this.NamespaceName);
                hash = (hash * 397) ^ (this.TypeName is null ? 0 : StringComparer.Ordinal.GetHashCode(this.TypeName));
                hash = (hash * 397) ^ (int)this.TableId;
                return hash;
            }
        }
    }
}
