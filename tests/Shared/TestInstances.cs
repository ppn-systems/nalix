// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Framework.Injection;
using Nalix.Network.RateLimiting;

namespace Nalix.Tests.Shared;

/// <summary>
/// Resets the process-wide <see cref="InstanceManager"/> between tests.
/// </summary>
/// <remarks>
/// A <see cref="ConnectionGuard"/> owns a <c>FileSystemWatcher</c>. Dropping one without disposing it leaks the
/// watcher, and on Linux with .NET 10 each watcher holds an inotify instance. The limit on those (128 by default) is
/// per user, so the leaks of one test process make the hosts of every other test process fail to start.
/// </remarks>
internal static class TestInstances
{
    /// <summary>
    /// Disposes the registered <see cref="ConnectionGuard"/>, then drops every registration. The other instances
    /// are not disposed, because tests share them (task manager, object pools).
    /// </summary>
    public static void Clear()
    {
        InstanceManager.Instance.GetExistingInstance<ConnectionGuard>()?.Dispose();
        InstanceManager.Instance.Clear(dispose: false);
    }
}
