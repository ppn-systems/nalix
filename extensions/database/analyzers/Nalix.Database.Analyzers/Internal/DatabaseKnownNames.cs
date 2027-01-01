// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;

namespace Nalix.Database.Analyzers.Internal;

internal static class DatabaseKnownNames
{
    internal const string TableAttributeMetadataName = "Nalix.Database.Abstractions.Attributes.TableAttribute";
    internal const string KeyAttributeMetadataName = "Nalix.Database.Abstractions.Attributes.KeyAttribute";
    internal const string IndexAttributeMetadataName = "Nalix.Database.Abstractions.Attributes.IndexAttribute";
    internal const string AutoIncrementAttributeMetadataName = "Nalix.Database.Abstractions.Attributes.AutoIncrementAttribute";
    internal const string ForeignKeyAttributeMetadataName = "Nalix.Database.Abstractions.Attributes.ForeignKeyAttribute";
    internal const string ColumnDefaultAttributeMetadataName = "Nalix.Database.Abstractions.Attributes.ColumnDefaultAttribute";
    internal const string DatabaseContextAttributeMetadataName = "Nalix.Database.Abstractions.Attributes.DatabaseContextAttribute";
    internal const string DatabaseContextMetadataName = "Nalix.Database.DatabaseContext";
    internal const string DatabaseTableMetadataName = "Nalix.Database.DatabaseTable`2";

    /// <summary>
    /// Members that the schema generator emits into every [Table] struct; a user member or a table type with one of
    /// these names makes the generated code fail with CS0102 or CS0542.
    /// </summary>
    internal static readonly ImmutableHashSet<string> GeneratedTableMemberNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "s_tableSchema",
        "s_primaryKeyCodec",
        "IndexKeyCodec_Primary",
        "Schema",
        "TableName",
        "GetKey",
        "SetKey",
        "PrimaryKeyCodec",
        "AcceptRowBinder",
        "CollectReferencedBlobs",
        "CreateIndexes",
        "CreateForeignKeys",
        "GetSerializedSize",
        "GetHeapSize",
        "Write",
        "Read",
        "ReadCompatible");

    /// <summary>Prefixes of private nested types the schema generator emits, followed by an ordinal.</summary>
    internal static readonly ImmutableArray<string> GeneratedTableNestedTypePrefixes = ["FkMeta_", "IndexComparer_", "IndexKeyCodec_"];

    internal const string GuidMetadataName = "System.Guid";
    internal const string ReadOnlyMemoryMetadataName = "System.ReadOnlyMemory`1";
    internal const string Bytes32MetadataName = "Nalix.Abstractions.Primitives.Bytes32";
    internal const string BlobIdMetadataName = "Nalix.Database.Abstractions.Primitives.BlobId";

    internal const string ArgName = "Name";
    internal const string ArgIsOrdered = "IsOrdered";
}
