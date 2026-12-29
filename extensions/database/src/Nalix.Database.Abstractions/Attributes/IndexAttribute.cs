// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Declares a secondary or unique index on a <see cref="TableAttribute"/> struct or member.
/// </summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = true, Inherited = false)]
public sealed class IndexAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IndexAttribute"/> class on a member.
    /// </summary>
    public IndexAttribute()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexAttribute"/> class targeting a named property or field.
    /// </summary>
    /// <param name="propertyName">The indexed member name.</param>
    public IndexAttribute(string propertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        this.PropertyName = propertyName;
    }

    /// <summary>
    /// Gets the optional indexed member name when declared at the struct level.
    /// </summary>
    public string? PropertyName { get; }

    /// <summary>
    /// Gets or sets the optional explicit index name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the index enforces uniqueness.
    /// </summary>
    public bool IsUnique { get; set; }
}
