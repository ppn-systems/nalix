// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("cold_audit_logs", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct ColdAuditLogRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index]
    public uint ActorId;

    [Index(IsOrdered = true)]
    public long TimestampMs;

    public string Message;
}
