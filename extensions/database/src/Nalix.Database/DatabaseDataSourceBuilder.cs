// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Migrations;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Environment.IO;
using Nalix.Environment.Time;

namespace Nalix.Database;

/// <summary>
/// Fluently configures and constructs a <see cref="DatabaseDataSource"/> instance.
/// </summary>
public sealed class DatabaseDataSourceBuilder
{
    private readonly DatabaseOptions _options = new();
    private readonly List<Func<ushort, int, ITableStorage>> _tableFactories = [];
    private readonly HashSet<Type> _registeredRowTypes = [];
    private readonly List<IDatabaseMigration> _migrations = [];
    private IStorageDevice? _storageDevice;
    private string? _directoryPath;
    private bool _useDefaultDirectory;
    private bool _useVolatileMemory;
    private TimeProvider _timeProvider = Clock.TimeProvider;

    /// <summary>
    /// Configures engine options such as <see cref="DatabaseOptions.PageSlotCapacity"/>,
    /// <see cref="DatabaseOptions.SyncMode"/>, and WAL buffering.
    /// </summary>
    /// <param name="configure">The options callback.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder Configure(Action<DatabaseOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_options);
        return this;
    }

    /// <summary>
    /// Configures WAL segments and snapshots to persist inside Nalix's standard <see cref="Directories.DatabaseDirectory"/>.
    /// </summary>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseDefaultDirectory()
    {
        _useDefaultDirectory = true;
        _directoryPath = null;
        _storageDevice = null;
        return this;
    }

    /// <summary>
    /// Configures WAL segments and snapshots to persist inside <paramref name="directoryPath"/>.
    /// </summary>
    /// <param name="directoryPath">The directory path on disk.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        _useDefaultDirectory = false;
        _directoryPath = directoryPath;
        _storageDevice = null;
        return this;
    }

    /// <summary>
    /// Configures a pure in-memory storage device (default when no directory or custom device is specified).
    /// </summary>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseInMemoryStorage()
    {
        _useDefaultDirectory = false;
        _directoryPath = null;
        _storageDevice = null;
        return this;
    }

    /// <summary>
    /// Configures pure in-memory storage with Write-Ahead Logging disabled (<see cref="WalSyncMode.Disabled"/>)
    /// for maximum throughput on volatile state.
    /// </summary>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseVolatileMemory()
    {
        _useDefaultDirectory = false;
        _directoryPath = null;
        _storageDevice = null;
        _useVolatileMemory = true;
        return this;
    }

    /// <summary>
    /// Configures a custom or simulated <see cref="IStorageDevice"/> (such as <see cref="InMemoryStorageDevice"/>).
    /// </summary>
    /// <param name="storageDevice">The storage device implementation.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseStorageDevice(IStorageDevice storageDevice)
    {
        ArgumentNullException.ThrowIfNull(storageDevice);
        _useDefaultDirectory = false;
        _directoryPath = null;
        _storageDevice = storageDevice;
        return this;
    }

    /// <summary>
    /// Configures the <see cref="TimeProvider"/> used for WAL commit timestamps (defaults to <see cref="Clock.TimeProvider"/>).
    /// </summary>
    /// <param name="timeProvider">The time provider instance.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseTimeProvider(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        return this;
    }

    /// <summary>
    /// Enables or disables automatic compatible schema evolution (added <c>[ColumnDefault]</c> columns, dropped columns, and lossless numeric widening).
    /// </summary>
    /// <param name="enabled">Whether compatible schema upgrades are enabled.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder EnableAutomaticSchemaUpgrade(bool enabled = true)
    {
        _options.AllowAutomaticSchemaUpgrade = enabled;
        return this;
    }

    /// <summary>
    /// Registers an <see cref="IDatabaseMigration"/> step and enables automatic schema evolution and <see cref="MigrationHistoryRow"/> tracking.
    /// </summary>
    /// <typeparam name="TMigration">The migration type.</typeparam>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder AddMigration<TMigration>()
        where TMigration : IDatabaseMigration, new()
        => this.AddMigration(new TMigration());

    /// <summary>
    /// Registers an <see cref="IDatabaseMigration"/> step and enables automatic schema evolution and <see cref="MigrationHistoryRow"/> tracking.
    /// </summary>
    /// <param name="migration">The migration instance.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder AddMigration(IDatabaseMigration migration)
    {
        ArgumentNullException.ThrowIfNull(migration);
        _ = this.RegisterTable<string, MigrationHistoryRow>();
        _options.AllowAutomaticSchemaUpgrade = true;
        _migrations.Add(migration);
        return this;
    }

    /// <summary>
    /// Registers a source-generated table row type with the database engine.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated <c>partial struct</c> row type.</typeparam>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder RegisterTable<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        if (!_registeredRowTypes.Add(typeof(TRow)))
        {
            return this;
        }

        _tableFactories.Add(static (ordinal, slotCapacity) => new TableStorage<TKey, TRow>(ordinal, slotCapacity));
        return this;
    }

    /// <summary>
    /// Builds and recovers the <see cref="DatabaseDataSource"/> instance.
    /// </summary>
    /// <returns>An initialized <see cref="DatabaseDataSource"/>.</returns>
    public DatabaseDataSource Build()
    {
        if (_useVolatileMemory)
        {
            _options.SyncMode = WalSyncMode.Disabled;
        }

        _options.Validate();

        IStorageDevice device;
        bool ownsDevice;
        if (_storageDevice is not null)
        {
            device = _storageDevice;
            ownsDevice = false;
        }
        else if (_useDefaultDirectory || !string.IsNullOrWhiteSpace(_directoryPath))
        {
            string targetDir = !string.IsNullOrWhiteSpace(_directoryPath)
                ? _directoryPath
                : (!string.IsNullOrWhiteSpace(_options.DirectoryPath) ? _options.DirectoryPath : Directories.DatabaseDirectory);
            device = new FileSystemStorageDevice(targetDir);
            ownsDevice = true;
        }
        else if (!string.IsNullOrWhiteSpace(_options.DirectoryPath))
        {
            device = new FileSystemStorageDevice(_options.DirectoryPath);
            ownsDevice = true;
        }
        else
        {
            device = new InMemoryStorageDevice();
            ownsDevice = true;
        }

        return new DatabaseDataSource(_options, device, ownsDevice, _timeProvider, _tableFactories, _migrations);
    }
}
