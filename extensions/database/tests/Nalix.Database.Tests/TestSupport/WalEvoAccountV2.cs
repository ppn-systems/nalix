// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("wal_evo_accounts")]
public partial struct WalEvoAccountV2
{
    [Key]
    public uint Id;

    public long Coins;

    [ColumnDefault(5)]
    public int? Tier;

    [ColumnDefault("member")]
    public string Rank;
}
