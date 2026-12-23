// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Harness.Contracts.Wire;

/// <summary>
/// Application-level status codes returned by harness replies.
/// </summary>
public enum HarnessStatus : byte
{
    /// <summary>The operation completed successfully.</summary>
    Ok = 0,

    /// <summary>One or more request parameters failed validation.</summary>
    InvalidArgument = 1,

    /// <summary>Client wire protocol version does not match the server.</summary>
    VersionMismatch = 2,

    /// <summary>Caller is not authorized to perform the requested operation.</summary>
    Unauthorized = 3,

    /// <summary>Requested key or resource was not found.</summary>
    NotFound = 4,

    /// <summary>Configured in-memory capacity limit was reached.</summary>
    CapacityExceeded = 5
}

/// <summary>
/// Lifecycle actions supported by <c>ServerControlRequest</c>.
/// </summary>
public enum ServerControlAction : byte
{
    /// <summary>Query current server status, uptime, and counters.</summary>
    Status = 0,

    /// <summary>Gracefully tear down and rebuild the in-process Nalix host.</summary>
    ReloadRuntime = 1,

    /// <summary>Exit the host process cleanly so Docker/systemd restarts it.</summary>
    RestartProcess = 2,

    /// <summary>Shut down the host process cleanly.</summary>
    Shutdown = 3,

    /// <summary>Enable TCP HAProxy Proxy Protocol v2 and reload runtime.</summary>
    EnableTcpProxyProtocol = 4,

    /// <summary>Disable TCP HAProxy Proxy Protocol v2 and reload runtime.</summary>
    DisableTcpProxyProtocol = 5
}

/// <summary>
/// Configuration management operations supported by <c>ServerConfigRequest</c>.
/// </summary>
public enum ServerConfigOperation : byte
{
    /// <summary>Fetch active <c>server.ini</c>, trusted proxies, and IP blacklist text.</summary>
    Get = 0,

    /// <summary>Validate, persist, and hot-reload configuration in-place without dropping connections.</summary>
    ApplyHotReload = 1,

    /// <summary>Validate, persist, reload configuration, and rebuild the in-process Nalix runtime (Gen +1).</summary>
    ApplyAndReloadRuntime = 2,

    /// <summary>Restore lab benchmark defaults on disk and rebuild the in-process Nalix runtime.</summary>
    ResetLabDefaults = 3,

    /// <summary>Restore the last backup snapshot (<c>.bak</c>) and rebuild the in-process Nalix runtime.</summary>
    RollbackBackup = 4
}
