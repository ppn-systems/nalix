// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("hardening_nodes")]
public partial struct HardeningNode
{
    [Key]
    public uint Id;

    [Index]
    [ForeignKey(typeof(HardeningNode), OnDelete = ReferentialAction.Cascade)]
    public uint? ParentId;

    [ForeignKey(typeof(HardeningFaction), OnDelete = ReferentialAction.SetDefault)]
    public uint FactionId;

    public int? BonusScore;
}
