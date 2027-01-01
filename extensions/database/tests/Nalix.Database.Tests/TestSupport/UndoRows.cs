// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Options;

namespace Nalix.Database.Tests.TestSupport;

[Table("undo_items", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct UndoItemRow
{
    [Key]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Code;

    [Index(IsUnique = true, IsOrdered = true)]
    public long Rank;

    [Index(IsOrdered = true)]
    public long Group;

    public byte[] Payload;
}

[Table("undo_parts", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct UndoPartRow
{
    [Key]
    public ulong Id;

    [Index]
    [ForeignKey(typeof(UndoItemRow), OnDelete = ReferentialAction.Cascade)]
    public ulong ItemId;

    [Index(IsUnique = true)]
    public string Label;
}
