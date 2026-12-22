// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Identity;

namespace Nalix.Framework.Tasks;

/// <summary>
/// The handle returned for a worker whose attribute disables it: it never runs.
/// </summary>
internal sealed class NoOpWorkerHandle : IWorkerHandle
{
    public static readonly NoOpWorkerHandle Instance = new();

    private NoOpWorkerHandle() { }

    public ISnowflake Id => Identifiers.Snowflake.Empty;
    public string Name => "noop";
    public string Group => "noop";
    public long TotalRuns => 0;
    public long Progress => 0;
    public string? LastNote => null;
    public IWorkerOptions Options => new Nalix.Framework.Options.WorkerOptions { Tag = "noop" };
    public bool IsRunning => false;
    public DateTimeOffset StartedUtc => DateTimeOffset.UnixEpoch;
    public DateTimeOffset? LastHeartbeatUtc => null;

    public void Dispose() { }
}
