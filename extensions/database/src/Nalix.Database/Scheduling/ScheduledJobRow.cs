// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Scheduling;

/// <summary>
/// Persists a durable one-shot or recurring scheduled job inside the <c>__nalix_schedules</c> system table.
/// </summary>
[Table("__nalix_schedules")]
public partial struct ScheduledJobRow
{
    /// <summary>
    /// Gets or sets the unique auto-incremented job identifier.
    /// </summary>
    [Key]
    [AutoIncrement]
    public ulong Id { get; set; }

    /// <summary>
    /// Gets or sets the UTC Unix timestamp in milliseconds when the job is next due.
    /// </summary>
    [Index(IsOrdered = true)]
    public long NextRunAtUnixMs { get; set; }

    /// <summary>
    /// Gets or sets the recurrence interval in milliseconds, or <c>0</c> for one-shot jobs.
    /// </summary>
    public long IntervalMs { get; set; }

    /// <summary>
    /// Gets or sets the registered handler key for this job.
    /// </summary>
    [Index]
    public string JobType { get; set; }

    /// <summary>
    /// Gets or sets the optional serialized job payload bytes.
    /// </summary>
    public byte[] Payload { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of consecutive retry attempts before giving up or advancing.
    /// </summary>
    public int MaxRetries { get; set; }

    /// <summary>
    /// Gets or sets the current consecutive failure count.
    /// </summary>
    public int RetryCount { get; set; }
}
