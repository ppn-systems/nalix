// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[DatabaseContext]
public sealed partial class TieredAndFilesDbContext : DatabaseContext
{
    public DatabaseTable<ulong, ColdAuditLogRow> AuditLogs { get; }
    public DatabaseTable<ulong, PlayerReplayRow> Replays { get; }
    public DatabaseTable<ulong, ApiTokenRow> Tokens { get; }
}
