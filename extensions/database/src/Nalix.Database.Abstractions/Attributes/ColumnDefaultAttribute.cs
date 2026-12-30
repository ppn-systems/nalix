// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Specifies a compile-time default value applied to a column when migrating or reading older schema snapshots.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class ColumnDefaultAttribute : Attribute
{
    /// <summary>
    /// Gets the boxed compile-time default value.
    /// </summary>
    public object Value { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="bool"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(bool value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="byte"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(byte value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with an <see cref="sbyte"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(sbyte value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="short"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(short value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="ushort"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(ushort value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with an <see cref="int"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(int value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="uint"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(uint value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="long"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(long value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="ulong"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(ulong value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="float"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(float value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="double"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(double value) => this.Value = value;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnDefaultAttribute"/> class with a <see cref="string"/> default value.
    /// </summary>
    /// <param name="value">The default value.</param>
    public ColumnDefaultAttribute(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        this.Value = value;
    }
}
