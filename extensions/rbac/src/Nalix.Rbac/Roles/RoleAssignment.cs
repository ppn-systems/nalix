// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Rbac.Roles;

/// <summary>
/// Represents an assigned role slug with an optional UTC expiration timestamp for time-boxed grants.
/// </summary>
public readonly struct RoleAssignment : IEquatable<RoleAssignment>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RoleAssignment"/> struct.
    /// </summary>
    /// <param name="roleSlug">The role slug to assign.</param>
    /// <param name="expiresAtUtc">Optional UTC expiration timestamp; <see langword="null"/> indicates a permanent assignment.</param>
    public RoleAssignment(string roleSlug, DateTimeOffset? expiresAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roleSlug);
        this.RoleSlug = roleSlug.Trim().ToLowerInvariant();
        this.ExpiresAtUtc = expiresAtUtc;
    }

    /// <summary>
    /// Gets the normalized lowercase role slug.
    /// </summary>
    public string RoleSlug { get; }

    /// <summary>
    /// Gets the optional UTC expiration timestamp, or <see langword="null"/> if permanent.
    /// </summary>
    public DateTimeOffset? ExpiresAtUtc { get; }

    /// <summary>
    /// Returns <see langword="true"/> when this assignment is active at <paramref name="nowUtc"/>.
    /// </summary>
    /// <param name="nowUtc">The UTC timestamp to evaluate against.</param>
    /// <returns><see langword="true"/> if permanent or not yet expired; otherwise, <see langword="false"/>.</returns>
    public bool IsLiveAt(DateTimeOffset nowUtc)
        => this.ExpiresAtUtc is null || this.ExpiresAtUtc.Value > nowUtc;

    /// <inheritdoc/>
    public bool Equals(RoleAssignment other)
        => string.Equals(this.RoleSlug, other.RoleSlug, StringComparison.Ordinal) &&
           Nullable.Equals(this.ExpiresAtUtc, other.ExpiresAtUtc);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RoleAssignment other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.RoleSlug, this.ExpiresAtUtc);

    /// <summary>
    /// Compares two <see cref="RoleAssignment"/> values for equality.
    /// </summary>
    public static bool operator ==(RoleAssignment left, RoleAssignment right) => left.Equals(right);

    /// <summary>
    /// Compares two <see cref="RoleAssignment"/> values for inequality.
    /// </summary>
    public static bool operator !=(RoleAssignment left, RoleAssignment right) => !left.Equals(right);
}
