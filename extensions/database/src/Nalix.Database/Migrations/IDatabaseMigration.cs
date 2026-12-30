// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Migrations;

/// <summary>
/// Represents an idempotent, transactional database migration step tracked in <see cref="MigrationHistoryRow"/>.
/// </summary>
public interface IDatabaseMigration
{
    /// <summary>
    /// Gets the unique, ordered migration identifier (for example <c>"20261230_001_InitialSchema"</c>).
    /// </summary>
    string MigrationId { get; }

    /// <summary>
    /// Gets a short human-readable description of the migration.
    /// </summary>
    string Description { get; }

    /// <summary>
    /// Applies data or seed transformations inside an atomic <see cref="DatabaseTransaction"/>.
    /// </summary>
    /// <param name="transaction">The active write transaction.</param>
    void Up(DatabaseTransaction transaction);
}
