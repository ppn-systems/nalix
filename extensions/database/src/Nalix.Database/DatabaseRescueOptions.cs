// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database;

/// <summary>
/// Options for <see cref="DatabaseDataSourceBuilder.OpenRescue(DatabaseRescueOptions)"/>.
/// </summary>
public sealed class DatabaseRescueOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether the intact commits behind a damaged or missing part of the write-ahead log are
    /// applied too. The default is <see langword="false"/>: the rescued view is then a state the store really had.
    /// </summary>
    /// <remarks>
    /// With <see langword="true"/> the view holds more rows, but it can mix states: a row that a lost commit deleted or changed
    /// is shown as it was before. <see cref="DatabaseRescueReport.CommitsAppliedBehindDamage"/> says how many commits were added.
    /// </remarks>
    public bool IncludeCommitsBehindDamage { get; set; }
}
