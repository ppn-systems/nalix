// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Describes a declared foreign key relationship between a dependent column and a principal table primary key.
/// </summary>
public sealed class ForeignKeySchema
{
    /// <summary>
    /// Gets the zero-based ordinal of the dependent column on this table.
    /// </summary>
    public ushort ColumnOrdinal { get; }

    /// <summary>
    /// Gets the dependent column name.
    /// </summary>
    public string ColumnName { get; }

    /// <summary>
    /// Gets the principal table identifier.
    /// </summary>
    public TableId PrincipalTableId { get; }

    /// <summary>
    /// Gets the principal table name.
    /// </summary>
    public string PrincipalTableName { get; }

    /// <summary>
    /// Gets the referential action applied when a principal row is deleted.
    /// </summary>
    public ReferentialAction OnDelete { get; }

    /// <summary>
    /// Gets a value indicating whether <c>default</c> values skip principal validation.
    /// </summary>
    public bool IsOptional { get; }

    /// <summary>
    /// Gets the secondary index ordinal covering the dependent column, or <c>-1</c> if unindexed.
    /// </summary>
    public int DependentIndexOrdinal { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ForeignKeySchema"/> class.
    /// </summary>
    /// <param name="columnOrdinal">The zero-based dependent column ordinal.</param>
    /// <param name="columnName">The dependent column name.</param>
    /// <param name="principalTableId">The principal table identifier.</param>
    /// <param name="principalTableName">The principal table name.</param>
    /// <param name="onDelete">The delete referential action.</param>
    /// <param name="isOptional">Whether <c>default</c> values skip principal validation.</param>
    /// <param name="dependentIndexOrdinal">The secondary index ordinal on the dependent column, or <c>-1</c>.</param>
    public ForeignKeySchema(
        ushort columnOrdinal,
        string columnName,
        TableId principalTableId,
        string principalTableName,
        ReferentialAction onDelete,
        bool isOptional,
        int dependentIndexOrdinal = -1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalTableName);

        this.ColumnOrdinal = columnOrdinal;
        this.ColumnName = columnName;
        this.PrincipalTableId = principalTableId;
        this.PrincipalTableName = principalTableName;
        this.OnDelete = onDelete;
        this.IsOptional = isOptional;
        this.DependentIndexOrdinal = dependentIndexOrdinal;
    }
}
