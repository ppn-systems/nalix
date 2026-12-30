// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("ef_audit")]
public partial struct EfAuditOwner
{
    [Key]
    public uint Id;

    [ForeignKey(typeof(EfGuild), OnDelete = ReferentialAction.Restrict)]
    public uint GuildId;
}
