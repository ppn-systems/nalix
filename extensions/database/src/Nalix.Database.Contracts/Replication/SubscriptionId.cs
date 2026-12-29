// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Identifies a client-registered logical replication subscription on a transport connection.
/// </summary>
public readonly struct SubscriptionId : IEquatable<SubscriptionId>
{
    /// <summary>
    /// Gets the raw unsigned 32-bit subscription identifier.
    /// </summary>
    public uint Value { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SubscriptionId"/> struct.
    /// </summary>
    /// <param name="value">The raw subscription identifier value.</param>
    public SubscriptionId(uint value) => this.Value = value;

    /// <inheritdoc/>
    public bool Equals(SubscriptionId other) => this.Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SubscriptionId other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <inheritdoc/>
    public override string ToString() => this.Value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Determines whether two <see cref="SubscriptionId"/> instances are equal.
    /// </summary>
    public static bool operator ==(SubscriptionId left, SubscriptionId right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="SubscriptionId"/> instances are not equal.
    /// </summary>
    public static bool operator !=(SubscriptionId left, SubscriptionId right) => !left.Equals(right);
}
