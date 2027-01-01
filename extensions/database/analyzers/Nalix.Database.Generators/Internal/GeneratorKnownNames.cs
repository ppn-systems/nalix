// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Generators.Internal;

internal static class GeneratorKnownNames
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
    internal const string DatabaseDataSourceMetadataName = "Nalix.Database.DatabaseDataSource";
    internal const string DatabasePartitionMetadataName = "Nalix.Database.Concurrency.DatabasePartition";

    internal const string GuidMetadataName = "System.Guid";
    internal const string ReadOnlyMemoryMetadataName = "System.ReadOnlyMemory`1";
    internal const string Bytes32MetadataName = "Nalix.Abstractions.Primitives.Bytes32";
    internal const string BlobIdMetadataName = "Nalix.Database.Abstractions.Primitives.BlobId";

    internal const string ArgName = "Name";
    internal const string ArgIsEphemeral = "IsEphemeral";
    internal const string ArgEvictionPolicy = "EvictionPolicy";
    internal const string ArgIsUnique = "IsUnique";
    internal const string ArgIsOrdered = "IsOrdered";
    internal const string ArgOnDelete = "OnDelete";
    internal const string ArgIsOptional = "IsOptional";
}
