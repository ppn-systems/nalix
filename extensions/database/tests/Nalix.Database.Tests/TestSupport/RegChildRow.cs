// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("reg_child")]
public partial struct RegChildRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Code;

    [ForeignKey(typeof(RegParentRow), OnDelete = ReferentialAction.Restrict)]
    public uint ParentId;
}
