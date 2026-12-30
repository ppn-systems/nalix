// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("arena_players")]
[Index(nameof(GuildId), nameof(Score), IsOrdered = true)]
public partial struct ArenaPlayer
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Name;

    public uint GuildId;

    [Index(IsOrdered = true)]
    public int Score;

    public ReadOnlyMemory<byte> Badge;
}
