// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Abstractions.Tests.TestSupport;

[Table("players")]
[Index(nameof(ZoneId))]
public partial struct TestPlayerRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Username;

    public uint ZoneId;
    public int Health;
    public Guid SessionToken;
    public byte[] AvatarHash;
}
