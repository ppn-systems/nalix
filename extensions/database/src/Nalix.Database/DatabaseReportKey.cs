// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database;

/// <summary>
/// Keys used to register <c>Nalix.Database</c> components in <c>ReportRegistry.Instance</c>.
/// </summary>
public enum DatabaseReportKey
{
    /// <summary>
    /// Diagnostic key for the active <see cref="DatabaseDataSource"/>.
    /// </summary>
    DataSource = 1,

    /// <summary>
    /// Diagnostic key for the active <see cref="Concurrency.DatabasePartition"/>.
    /// </summary>
    Partition = 2
}
