// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Internal.Wal;

/// <summary>
/// A row change read from the log, encoded with the columns that the table had when it was written.
/// </summary>
internal readonly ref struct WalOperation(
    TableId tableId,
    ChangeAction action,
    ReadOnlySpan<byte> row,
    uint writerSchemaHash,
    ColumnSchema[] writerColumns)
{
    public readonly TableId TableId = tableId;
    public readonly ChangeAction Action = action;
    public readonly ReadOnlySpan<byte> Row = row;
    public readonly uint WriterSchemaHash = writerSchemaHash;
    public readonly ColumnSchema[] WriterColumns = writerColumns;
}
