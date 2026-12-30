// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Migrations;

/// <summary>
/// Records applied <see cref="IDatabaseMigration"/> steps in the <c>__nalix_migrations</c> system table.
/// </summary>
[Table("__nalix_migrations")]
public partial struct MigrationHistoryRow
{
    /// <summary>
    /// Gets or sets the unique migration identifier.
    /// </summary>
    [Key]
    public string MigrationId { get; set; }

    /// <summary>
    /// Gets or sets the UTC Unix timestamp in milliseconds when the migration was applied.
    /// </summary>
    public long AppliedAtUnixMs { get; set; }

    /// <summary>
    /// Gets or sets the migration description.
    /// </summary>
    public string Description { get; set; }
}
