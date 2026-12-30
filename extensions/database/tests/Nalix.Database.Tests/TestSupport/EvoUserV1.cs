// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("evo_users")]
public partial struct EvoUserV1
{
    [Key]
    public uint Id;
    public int Score;
    public string LegacyNote;
}
