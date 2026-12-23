// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Validation;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Runtime.Options;

/// <summary>
/// Configures how packet broadcasts and multicasts treat a connection that reads slower than it is sent to.
/// </summary>
[IniComment("Broadcast configuration — bounds how far one slow connection may fall behind the others")]
public sealed partial class BroadcastOptions : ConfigurationLoader, IValidatableConfiguration
{
    /// <summary>
    /// Maximum number of broadcast packets that may wait for one connection.
    /// Default: 1024.
    /// </summary>
    [IniComment("Maximum broadcast packets waiting per connection (default 1024)")]
    [ValueRange(1, 1_000_000)]
    public int MaxPendingPackets { get; set; } = 1024;

    /// <summary>
    /// How long (milliseconds) a connection may stay behind once its queue is full. Broadcasts wait for room until
    /// then; a connection that has not caught up by that time is disconnected. Set to 0 to disconnect it as soon as
    /// the queue is full.
    /// Default: 2000.
    /// </summary>
    [IniComment("Milliseconds a connection with a full queue may stay behind before it is disconnected (default 2000)")]
    [ValueRange(0, 600_000)]
    public int SlowConsumerGraceMs { get; set; } = 2_000;

    /// <summary>
    /// Validates option values.
    /// </summary>
    public void Validate() => this.ValidateDataAnnotations();
}
