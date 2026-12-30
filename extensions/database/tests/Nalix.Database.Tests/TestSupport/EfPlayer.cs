// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("ef_players")]
public partial struct EfPlayer
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index]
    [ForeignKey(typeof(EfGuild), OnDelete = ReferentialAction.Cascade)]
    public uint GuildId;

    [Index(IsOrdered = true)]
    public int Level;

    public string Name;
}
