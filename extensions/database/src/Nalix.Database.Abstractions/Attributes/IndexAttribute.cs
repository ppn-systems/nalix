// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Declares a secondary, unique, composite, or ordered index on a <see cref="TableAttribute"/> struct or member.
/// </summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = true, Inherited = false)]
public sealed class IndexAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IndexAttribute"/> class on a member.
    /// </summary>
    public IndexAttribute() => this.PropertyNames = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexAttribute"/> class targeting a named property or field.
    /// </summary>
    /// <param name="propertyName">The indexed member name.</param>
    public IndexAttribute(string propertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        this.PropertyName = propertyName;
        this.PropertyNames = [propertyName];
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexAttribute"/> class targeting a 2-column composite index.
    /// </summary>
    /// <param name="firstPropertyName">The first indexed member name.</param>
    /// <param name="secondPropertyName">The second indexed member name.</param>
    public IndexAttribute(string firstPropertyName, string secondPropertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstPropertyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(secondPropertyName);
        this.PropertyName = firstPropertyName;
        this.PropertyNames = [firstPropertyName, secondPropertyName];
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexAttribute"/> class targeting a 3-column composite index.
    /// </summary>
    /// <param name="firstPropertyName">The first indexed member name.</param>
    /// <param name="secondPropertyName">The second indexed member name.</param>
    /// <param name="thirdPropertyName">The third indexed member name.</param>
    public IndexAttribute(string firstPropertyName, string secondPropertyName, string thirdPropertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstPropertyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(secondPropertyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(thirdPropertyName);
        this.PropertyName = firstPropertyName;
        this.PropertyNames = [firstPropertyName, secondPropertyName, thirdPropertyName];
    }

    /// <summary>
    /// Gets the primary indexed member name when declared at the struct level.
    /// </summary>
    public string? PropertyName { get; }

    /// <summary>
    /// Gets the ordered list of indexed member names when declared at the struct level.
    /// </summary>
    public IReadOnlyList<string> PropertyNames { get; }

    /// <summary>
    /// Gets or sets the optional explicit index name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the index enforces uniqueness.
    /// </summary>
    public bool IsUnique { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the index maintains sorted order for range and top-K queries.
    /// </summary>
    public bool IsOrdered { get; set; }
}
