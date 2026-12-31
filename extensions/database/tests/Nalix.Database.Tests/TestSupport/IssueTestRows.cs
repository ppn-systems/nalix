// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("issue_msgs")]
public partial struct IssueMsg
{
    [Key]
    public ulong Id;
    public string Body;
}

[Table("issue_extra")]
public partial struct IssueExtra
{
    [Key]
    public ulong Id;
    public string Body;
}

[Table("issue_cold", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct IssueCold
{
    [Key]
    public ulong Id;
    public string Body;
}

[Table("issue_blobs")]
public partial struct IssueBlobRow
{
    [Key]
    public ulong Id;
    public byte[] Data;
}

[Table("issue_msgs")]
public partial struct IssueMsgV2
{
    [Key]
    public ulong Id;
    public string Body;

    [ColumnDefault("default-tag")]
    public string Tag;
}
