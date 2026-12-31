// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using Nalix.Abstractions.Security;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Security;

namespace Nalix.Database.Options;

/// <summary>
/// Configures encryption-at-rest behavior for <c>Nalix.Database</c>.
/// Intentionally separate from <see cref="DatabaseOptions"/> so key material and encryption settings are never persisted to <c>.ini</c> files.
/// </summary>
public sealed class DatabaseEncryptionOptions
{
    /// <summary>
    /// Gets the default encrypted page size in bytes (<c>4096</c>).
    /// </summary>
    public const int DefaultPageSize = 4096;

    /// <summary>
    /// Gets the minimum supported encrypted page size in bytes (<c>4096</c>).
    /// </summary>
    public const int MinPageSize = 4096;

    /// <summary>
    /// Gets the maximum supported encrypted page size in bytes (<c>65536</c>).
    /// </summary>
    public const int MaxPageSize = 65536;

    /// <summary>
    /// Gets or sets the AEAD cipher suite used to seal the key vault and database pages.
    /// Defaults to <see cref="CipherSuiteType.Chacha20Poly1305"/>.
    /// </summary>
    public CipherSuiteType CipherSuite { get; set; } = CipherSuiteType.Chacha20Poly1305;

    /// <summary>
    /// Gets or sets the logical plaintext page size in bytes (must be a power of two between <see cref="MinPageSize"/> and <see cref="MaxPageSize"/>).
    /// Defaults to <see cref="DefaultPageSize"/>.
    /// </summary>
    public int PageSize { get; set; } = DefaultPageSize;

    /// <summary>
    /// Gets or sets the policy applied when opening an existing unencrypted database directory with encryption enabled.
    /// Defaults to <see cref="DatabasePlaintextPolicy.Reject"/>.
    /// </summary>
    public DatabasePlaintextPolicy PlaintextPolicy { get; set; } = DatabasePlaintextPolicy.Reject;

    /// <summary>
    /// Gets or sets a value indicating whether directory (<c>0700</c>) and file (<c>0600</c>) permissions are restricted to the current user on Unix platforms.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool RestrictFilePermissions { get; set; } = true;

    /// <summary>
    /// Validates all configured encryption options and throws <see cref="DatabaseEncryptionException"/> if any setting is invalid.
    /// </summary>
    public void Validate()
    {
        if (this.CipherSuite is not CipherSuiteType.Chacha20Poly1305 and not CipherSuiteType.Salsa20Poly1305)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.InvalidConfiguration,
                $"CipherSuite '{this.CipherSuite}' is not supported for database encryption. Only AEAD suites (Chacha20Poly1305, Salsa20Poly1305) are permitted.");
        }

        if (this.PageSize < MinPageSize || this.PageSize > MaxPageSize || !BitOperations.IsPow2(this.PageSize))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.InvalidConfiguration,
                $"PageSize ({this.PageSize}) must be a power of two between {MinPageSize} and {MaxPageSize} bytes.");
        }

        if (!Enum.IsDefined(this.PlaintextPolicy))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.InvalidConfiguration,
                $"PlaintextPolicy '{this.PlaintextPolicy}' is not a defined value.");
        }
    }

    internal DatabaseEncryptionOptions Clone() => new()
    {
        CipherSuite = this.CipherSuite,
        PageSize = this.PageSize,
        PlaintextPolicy = this.PlaintextPolicy,
        RestrictFilePermissions = this.RestrictFilePermissions
    };
}
