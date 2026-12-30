// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;

namespace Nalix.Database.Benchmarks;

internal sealed class DatabaseBenchmarkConfig : ManualConfig
{
    public DatabaseBenchmarkConfig()
    {
        _ = this.AddDiagnoser(MemoryDiagnoser.Default);
        _ = this.AddColumn(StatisticColumn.P95);
    }
}
