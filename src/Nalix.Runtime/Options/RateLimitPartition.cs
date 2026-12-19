// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Runtime.Options;

/// <summary>
/// Selects the key that rate-limit buckets are partitioned by.
/// </summary>
public enum RateLimitPartition : byte
{
    /// <summary>
    /// Buckets are keyed by the remote endpoint (IP address). Every connection behind the same address shares one bucket.
    /// This is the default and matches the behavior of previous releases.
    /// </summary>
    Endpoint = 0,

    /// <summary>
    /// Buckets are keyed by connection, so a misbehaving connection only throttles and locks out itself.
    /// An optional bounded per-endpoint aggregate bucket (see
    /// <see cref="TokenBucketOptions.EndpointAggregateMultiplier"/>) caps what one address can send in total.
    /// </summary>
    Connection = 1
}
