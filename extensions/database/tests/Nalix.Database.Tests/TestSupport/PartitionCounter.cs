// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("part_counters")]
public partial struct PartitionCounter
{
    [Key]
    public ulong Id;
    public int Value;
}
