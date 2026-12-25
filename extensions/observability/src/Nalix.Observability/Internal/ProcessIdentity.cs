// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using System.Runtime;
using Nalix.Abstractions;

namespace Nalix.Observability.Internal;

/// <summary>
/// Which application and runtime settings this is: what cannot change while the process runs.
/// </summary>
internal readonly record struct ProcessIdentity(bool ServerGc, string? NalixVersion, string? AppName, string? AppVersion)
{
    /// <summary>The identity of this process, read once.</summary>
    public static ProcessIdentity Current { get; } = READ();

    private static ProcessIdentity READ()
    {
        Assembly? app = Assembly.GetEntryAssembly();
        AssemblyName? name = app?.GetName();
        return new ProcessIdentity(
            GCSettings.IsServerGC,
            VERSION_OF(typeof(IReportable).Assembly),
            name?.Name,
            app is null ? null : VERSION_OF(app));
    }

    private static string? VERSION_OF(Assembly assembly)
        => assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString();
}
