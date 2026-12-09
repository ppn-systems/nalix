// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace Nalix.Integration.Tests;

/// <summary>
/// Gives every test process its own Nalix base directory. The default location is machine-wide, so concurrently
/// running test hosts (one per target framework) would otherwise share <c>default.ini</c>; a write from one
/// process triggers the configuration file watcher in the others, which re-binds options and silently discards
/// values the tests just configured.
/// </summary>
internal static class IsolatedConfigurationDirectory
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        if (!string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("NALIX_BASE_PATH")))
        {
            return;
        }

        string path = Path.Combine(Path.GetTempPath(), "nalix-tests", Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(path);
        System.Environment.SetEnvironmentVariable("NALIX_BASE_PATH", path);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception)
            {
                // Best effort: the OS temp cleaner removes leftovers.
            }
        };
    }
}