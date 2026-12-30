// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[DatabaseContext]
public sealed partial class GameDbContext : DatabaseContext
{
    public DatabaseTable<uint, EfGuild> Guilds => this.Set<uint, EfGuild>();
    public DatabaseTable<ulong, EfPlayer> Players => this.Set<ulong, EfPlayer>();
    public DatabaseTable<ulong, EfItem> Items => this.Set<ulong, EfItem>();
    public DatabaseTable<uint, EfAuditOwner> Audits => this.Set<uint, EfAuditOwner>();

    protected override void OnModelCreating(DatabaseModelBuilder modelBuilder)
    {
        _ = modelBuilder.Seed<uint, EfGuild>(new EfGuild
        {
            Id = 1U,
            Tag = "STAR",
            Name = "Starter Guild"
        });
    }
}
