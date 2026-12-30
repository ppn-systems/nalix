// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Migrations;

namespace Nalix.Database.Tests.TestSupport;

public sealed class WalEvoMigration : IDatabaseMigration
{
    public string MigrationId => "20261230_002_WalEvoMigration";
    public string Description => "Upgrade migrated V2 accounts";

    public void Up(DatabaseTransaction transaction)
    {
        _ = transaction.Table<uint, WalEvoAccountV2>().ExecuteUpdate(
            static (in WalEvoAccountV2 a) => a.Rank == "member",
            static (ref WalEvoAccountV2 a) => a.Rank = "wal_migrated");
    }
}
