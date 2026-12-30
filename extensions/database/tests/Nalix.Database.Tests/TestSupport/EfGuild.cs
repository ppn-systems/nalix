// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("ef_guilds")]
public partial struct EfGuild
{
    [Key]
    public uint Id;

    [Index(IsUnique = true)]
    public string Tag;

    public string Name;
}
