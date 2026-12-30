// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Hosting.Tests.TestSupport;

[Table("hosted_items")]
public partial struct HostedItem
{
    [Key]
    public ulong Id;
    public int Quantity;
}
