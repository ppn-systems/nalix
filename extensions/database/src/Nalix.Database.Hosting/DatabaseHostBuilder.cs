// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Migrations;
using Nalix.Database.Options;

namespace Nalix.Database.Hosting;

/// <summary>
/// Configures tables, storage, and engine options for hosted server-side <c>Nalix.Database</c> services.
/// </summary>
public sealed class DatabaseHostBuilder
{
    internal DatabaseDataSourceBuilder DataSourceBuilder { get; } = new();

    /// <summary>
    /// Configures engine options on the underlying <see cref="DatabaseDataSourceBuilder"/>.
    /// </summary>
    /// <param name="configure">The options callback.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder ConfigureOptions(Action<DatabaseOptions> configure)
    {
        _ = this.DataSourceBuilder.Configure(configure);
        return this;
    }

    /// <summary>
    /// Configures WAL segments and snapshots to persist inside Nalix's standard <c>Directories.DatabaseDirectory</c>.
    /// </summary>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseDefaultDirectory()
    {
        _ = this.DataSourceBuilder.UseDefaultDirectory();
        return this;
    }

    /// <summary>
    /// Configures an OS directory for WAL segments and snapshots.
    /// </summary>
    /// <param name="directoryPath">The directory path.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseDirectory(string directoryPath)
    {
        _ = this.DataSourceBuilder.UseDirectory(directoryPath);
        return this;
    }

    /// <summary>
    /// Configures pure in-memory storage (default).
    /// </summary>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseInMemoryStorage()
    {
        _ = this.DataSourceBuilder.UseInMemoryStorage();
        return this;
    }

    /// <summary>
    /// Configures pure in-memory storage with Write-Ahead Logging disabled (<see cref="Options.WalSyncMode.Disabled"/>).
    /// </summary>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseVolatileMemory()
    {
        _ = this.DataSourceBuilder.UseVolatileMemory();
        return this;
    }

    /// <summary>
    /// Configures a custom or simulated <see cref="IStorageDevice"/>.
    /// </summary>
    /// <param name="storageDevice">The storage device.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseStorageDevice(IStorageDevice storageDevice)
    {
        _ = this.DataSourceBuilder.UseStorageDevice(storageDevice);
        return this;
    }

    /// <summary>
    /// Enables encryption-at-rest using the specified 32-byte <see cref="Bytes32"/> master key and default <see cref="DatabaseEncryptionOptions"/>.
    /// </summary>
    /// <param name="masterKey">The 32-byte master key (KEK).</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseEncryption(Bytes32 masterKey)
    {
        _ = this.DataSourceBuilder.UseEncryption(masterKey);
        return this;
    }

    /// <summary>
    /// Enables encryption-at-rest using the specified 32-byte <see cref="Bytes32"/> master key and encryption configuration callback.
    /// </summary>
    /// <param name="masterKey">The 32-byte master key (KEK).</param>
    /// <param name="configure">The callback to configure <see cref="DatabaseEncryptionOptions"/>.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseEncryption(Bytes32 masterKey, Action<DatabaseEncryptionOptions> configure)
    {
        _ = this.DataSourceBuilder.UseEncryption(masterKey, configure);
        return this;
    }

    /// <summary>
    /// Enables encryption-at-rest using the specified 32-byte key span and optional encryption configuration callback.
    /// </summary>
    /// <param name="masterKey">The 32-byte master key span.</param>
    /// <param name="configure">An optional callback to configure <see cref="DatabaseEncryptionOptions"/>.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseEncryption(
        ReadOnlySpan<byte> masterKey,
        Action<DatabaseEncryptionOptions>? configure = null)
    {
        _ = this.DataSourceBuilder.UseEncryption(masterKey, configure);
        return this;
    }

    /// <summary>
    /// Configures the <see cref="TimeProvider"/> used for WAL commit timestamps.
    /// </summary>
    /// <param name="timeProvider">The time provider instance.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseTimeProvider(TimeProvider timeProvider)
    {
        _ = this.DataSourceBuilder.UseTimeProvider(timeProvider);
        return this;
    }

    /// <summary>
    /// Enables or disables automatic compatible schema evolution when loading snapshots.
    /// </summary>
    /// <param name="enabled">Whether compatible schema upgrades are enabled.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder EnableAutomaticSchemaUpgrade(bool enabled = true)
    {
        _ = this.DataSourceBuilder.EnableAutomaticSchemaUpgrade(enabled);
        return this;
    }

    /// <summary>
    /// Sets the monotonic application schema version (<c>0</c> = unversioned) to guard against opening databases written by newer application versions.
    /// </summary>
    /// <param name="schemaVersion">The non-negative schema version.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder UseSchemaVersion(int schemaVersion)
    {
        _ = this.DataSourceBuilder.UseSchemaVersion(schemaVersion);
        return this;
    }

    /// <summary>
    /// Registers an <see cref="IDatabaseMigration"/> step with the hosted database.
    /// </summary>
    /// <typeparam name="TMigration">The migration type.</typeparam>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder AddMigration<TMigration>()
        where TMigration : IDatabaseMigration, new()
    {
        _ = this.DataSourceBuilder.AddMigration<TMigration>();
        return this;
    }

    /// <summary>
    /// Registers an <see cref="IDatabaseMigration"/> step with the hosted database.
    /// </summary>
    /// <param name="migration">The migration instance.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder AddMigration(IDatabaseMigration migration)
    {
        _ = this.DataSourceBuilder.AddMigration(migration);
        return this;
    }

    /// <summary>
    /// Registers a source-generated table row schema without repeating its primary key type parameter.
    /// </summary>
    /// <typeparam name="TRow">The source-generated row struct type.</typeparam>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder RegisterTable<TRow>()
        where TRow : struct, ITableRow<TRow>
    {
        _ = this.DataSourceBuilder.RegisterTable<TRow>();
        return this;
    }

    /// <summary>
    /// Registers a source-generated table row schema with the hosted database.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated row struct type.</typeparam>
    /// <returns>This builder instance.</returns>
    public DatabaseHostBuilder RegisterTable<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        _ = this.DataSourceBuilder.RegisterTable<TKey, TRow>();
        return this;
    }
}
