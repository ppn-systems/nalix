// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("reg_tiered_logs", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct RegTieredLogRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    public string Payload;
}
