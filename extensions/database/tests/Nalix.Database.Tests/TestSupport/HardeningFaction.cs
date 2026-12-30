// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("hardening_factions")]
public partial struct HardeningFaction
{
    [Key]
    public uint Id;

    public string Name;
}
