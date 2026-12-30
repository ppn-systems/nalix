// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Internal.Wal;

internal delegate void WalOperationCallback(
    TableId tableId,
    ChangeAction action,
    ReadOnlySpan<byte> rowBytes,
    uint writerSchemaHash,
    ColumnSchema[] writerColumns);
