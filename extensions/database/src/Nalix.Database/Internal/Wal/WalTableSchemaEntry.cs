// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Internal.Wal;

internal readonly struct WalTableSchemaEntry(uint schemaHash, ColumnSchema[] columns)
{
    public readonly uint SchemaHash = schemaHash;
    public readonly ColumnSchema[] Columns = columns;
}
