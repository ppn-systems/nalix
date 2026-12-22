// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>Knows the assemblies that the rules for Nalix core code apply to.</summary>
internal static class CoreAssemblies
{
    internal static bool IsNalixCoreAssembly(string? assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName))
        {
            return false;
        }

        // Exact match against known Nalix Core assembly names.
        // Excludes test, benchmark, sample, and consumer assemblies.
        return assemblyName is
            "Nalix.Abstractions" or
            "Nalix.Codec" or
            "Nalix.Environment" or
            "Nalix.Framework" or
            "Nalix.Network" or
            "Nalix.Runtime" or
            "Nalix.SDK" or
            "Nalix.Observability" or
            "Nalix.Observability.Extensions" or
            "Nalix.Hosting";
    }
}
