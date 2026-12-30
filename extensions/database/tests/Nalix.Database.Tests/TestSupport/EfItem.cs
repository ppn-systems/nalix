// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("ef_items")]
public partial struct EfItem
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index]
    [ForeignKey(typeof(EfPlayer), OnDelete = ReferentialAction.Cascade)]
    public ulong OwnerId;

    public string Sku;
}
