// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[DatabaseContext]
public sealed partial class HardeningDbContext : DatabaseContext
{
    public DatabaseTable<uint, HardeningFaction> Factions { get; }
    public DatabaseTable<uint, HardeningNode> Nodes { get; }
    public DatabaseTable<uint, WalEvoAccountV2> Accounts { get; }

    protected override void OnModelCreating(DatabaseModelBuilder modelBuilder)
    {
        _ = modelBuilder.AddMigration<WalEvoMigration>();
        _ = modelBuilder.Seed(new HardeningFaction { Id = 0U, Name = "Neutral" });
        _ = modelBuilder.Seed(new HardeningFaction { Id = 1U, Name = "Order" });
    }
}
