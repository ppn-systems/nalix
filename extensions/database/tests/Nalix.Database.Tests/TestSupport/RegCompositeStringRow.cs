// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("reg_composite_strings")]
[Index(nameof(Tag), nameof(Rank), IsOrdered = true)]
public partial struct RegCompositeStringRow
{
    [Key]
    public uint Id;

    public string Tag;

    public int Rank;
}
