// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Serialization;

/// <summary>
/// Represents a single row mutation entry inside a binary WAL commit or replication change batch.
/// </summary>
/// <param name="TableId">The target table identifier.</param>
/// <param name="Action">The mutation kind.</param>
/// <param name="RowBytes">The serialized row bytes produced by <c>ITableRow&lt;T&gt;.Write</c>.</param>
public readonly record struct ChangeEntry(
    TableId TableId,
    ChangeAction Action,
    ReadOnlyMemory<byte> RowBytes);
