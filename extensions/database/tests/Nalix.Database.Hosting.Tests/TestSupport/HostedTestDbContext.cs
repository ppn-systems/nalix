// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Hosting.Tests.TestSupport;

[DatabaseContext]
public sealed partial class HostedTestDbContext : DatabaseContext
{
    public DatabaseTable<ulong, HostedItem> Items => this.Set<ulong, HostedItem>();
}
