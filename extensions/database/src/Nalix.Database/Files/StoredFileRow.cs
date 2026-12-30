// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Files;

/// <summary>
/// Records content-addressed external file metadata in the <c>__nalix_files</c> system table.
/// </summary>
[Table("__nalix_files")]
public partial struct StoredFileRow
{
    /// <summary>
    /// Gets or sets the 256-bit SHA-256 content identifier.
    /// </summary>
    [Key]
    public BlobId Id { get; set; }

    /// <summary>
    /// Gets or sets the uncompressed payload length in bytes.
    /// </summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the persisted on-disk payload length in bytes (including header/compression).
    /// </summary>
    public long StoredSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the stored chunks are LZ4-compressed.
    /// </summary>
    public bool IsCompressed { get; set; }

    /// <summary>
    /// Gets or sets the UTC Unix timestamp in milliseconds when this file was first stored.
    /// </summary>
    public long CreatedAtUnixMs { get; set; }

    /// <summary>
    /// Gets or sets the UTC Unix timestamp in milliseconds when this file was last uploaded or deduplicated.
    /// </summary>
    public long LastReferencedAtUnixMs { get; set; }

    /// <summary>
    /// Gets or sets the optional logical file name or label.
    /// </summary>
    public string Name { get; set; }
}
