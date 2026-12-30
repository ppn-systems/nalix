// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Benchmarks;

[Table("bench_accounts")]
public partial struct BenchAccount
{
    [Key]
    public ulong Id { get; set; }

    [Index(IsUnique = true)]
    public string Handle { get; set; }

    [Index(IsOrdered = true)]
    public long Balance { get; set; }

    public uint ShardId { get; set; }
}
