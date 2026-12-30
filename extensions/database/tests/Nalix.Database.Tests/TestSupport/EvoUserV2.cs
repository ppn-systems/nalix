// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("evo_users")]
public partial struct EvoUserV2
{
    [Key]
    public uint Id;

    // Widened from int -> long
    public long Score;

    // Newly added column with [ColumnDefault]
    [ColumnDefault(99)]
    public int VipRank;

    [ColumnDefault("starter")]
    public string Title;
}
