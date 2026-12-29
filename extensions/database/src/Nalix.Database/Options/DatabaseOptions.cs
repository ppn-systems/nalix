// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using Nalix.Abstractions;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Database.Options;

/// <summary>
/// Configuration options for the <c>Nalix.Database</c> storage and Write-Ahead Log (WAL) engine.
/// Binds from the <c>[Database]</c> section of Nalix's standard INI configuration file.
/// </summary>
[IniComment("Nalix.Database engine configuration — storage pages, WAL segments, and write buffering")]
public sealed partial class DatabaseOptions : ConfigurationLoader, IValidatableConfiguration
{
    /// <summary>
    /// Gets or sets the fixed size in bytes of each storage page (must be at least 4096 and a power of two).
    /// </summary>
    [IniComment("Fixed storage page size in bytes (minimum 4096, must be a power of two)")]
    public int PageSizeBytes { get; set; } = 65536;

    /// <summary>
    /// Gets or sets the maximum size in bytes of a single Write-Ahead Log (WAL) segment before rolling over.
    /// </summary>
    [IniComment("Maximum WAL segment size in bytes (default 1 GiB)")]
    public long MaxWalSegmentBytes { get; set; } = 1073741824L;

    /// <summary>
    /// Gets or sets the size in bytes of the Write-Ahead Log (WAL) buffer before flushing to storage.
    /// </summary>
    [IniComment("WAL write buffer size in bytes (minimum 4096)")]
    public int WalBufferBytes { get; set; } = 131072;

    /// <summary>
    /// Validates the configuration options.
    /// </summary>
    public void Validate()
    {
        if (this.PageSizeBytes < 4096 || !BitOperations.IsPow2((uint)this.PageSizeBytes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.PageSizeBytes),
                this.PageSizeBytes,
                "PageSizeBytes must be at least 4096 and a power of two.");
        }

        if (this.MaxWalSegmentBytes < this.PageSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.MaxWalSegmentBytes),
                this.MaxWalSegmentBytes,
                "MaxWalSegmentBytes must be greater than or equal to PageSizeBytes.");
        }

        if (this.WalBufferBytes < 4096)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.WalBufferBytes),
                this.WalBufferBytes,
                "WalBufferBytes must be at least 4096.");
        }
    }
}
