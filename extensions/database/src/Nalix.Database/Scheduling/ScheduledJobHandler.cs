// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Scheduling;

/// <summary>
/// Handles execution of a durable <see cref="ScheduledJobRow"/> inside a write transaction.
/// </summary>
/// <param name="transaction">The active write transaction.</param>
/// <param name="job">The due job metadata and payload.</param>
public delegate void ScheduledJobHandler(DatabaseTransaction transaction, ScheduledJobRow job);
