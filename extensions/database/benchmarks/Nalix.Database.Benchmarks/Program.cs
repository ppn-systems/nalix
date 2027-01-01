// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using BenchmarkDotNet.Running;

namespace Nalix.Database.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length > 0 && args[0] == "open-profile")
        {
            _ = OpenProfile.Run(args);
            return;
        }

        if (args.Length > 0 && args[0] == "tiered-repro")
        {
            _ = TieredRepro.Run(args);
            return;
        }

        if (args.Length > 0 && args[0] == "open-profile-child")
        {
            _ = OpenProfile.RunChildMode(args);
            return;
        }

        _ = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
