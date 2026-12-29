// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Defines the compile-time contract implemented by source-generated table row structs.
/// </summary>
/// <typeparam name="TSelf">The concrete row struct type.</typeparam>
public interface ITableRow<TSelf>
    where TSelf : struct, ITableRow<TSelf>
{
    /// <summary>
    /// Gets the canonical table name for <typeparamref name="TSelf"/>.
    /// </summary>
    static abstract string TableName { get; }
}
