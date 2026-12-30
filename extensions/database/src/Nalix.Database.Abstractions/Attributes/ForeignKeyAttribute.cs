// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Declares a strongly typed foreign key constraint referencing the primary key of <see cref="PrincipalTableType"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class ForeignKeyAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ForeignKeyAttribute"/> class.
    /// </summary>
    /// <param name="principalTableType">The principal <see cref="TableAttribute"/> struct type.</param>
    public ForeignKeyAttribute(Type principalTableType)
    {
        ArgumentNullException.ThrowIfNull(principalTableType);
        this.PrincipalTableType = principalTableType;
    }

    /// <summary>
    /// Gets the principal <see cref="TableAttribute"/> struct type referenced by this column.
    /// </summary>
    public Type PrincipalTableType { get; }

    /// <summary>
    /// Gets or sets the referential action applied when a referenced principal row is deleted.
    /// </summary>
    public ReferentialAction OnDelete { get; set; } = ReferentialAction.Restrict;

    /// <summary>
    /// Gets or sets a value indicating whether <c>default</c> values (<c>0</c> or <see langword="null"/>)
    /// represent an unassigned reference that skips principal validation.
    /// </summary>
    public bool IsOptional { get; set; }
}
