// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Migrations;

namespace Nalix.Database.Tests.TestSupport;

public sealed class SeedDefaultVipMigration : IDatabaseMigration
{
    public string MigrationId => "20261230_001_SeedDefaultTitle";
    public string Description => "Ensure all V2 users have a non-empty title";

    public void Up(DatabaseTransaction transaction)
    {
        _ = transaction.Table<uint, EvoUserV2>().ExecuteUpdate(
            static (in EvoUserV2 u) => string.IsNullOrEmpty(u.Title),
            static (ref EvoUserV2 u) => u.Title = "migrated");
    }
}
