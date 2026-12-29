// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Memory;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tables;

namespace Nalix.Database;

/// <summary>
/// Builds a configured <see cref="DatabaseDataSource"/> instance following the .NET Data / Npgsql data-source pattern.
/// </summary>
public sealed class DatabaseDataSourceBuilder
{
    private readonly DatabaseOptions _options = new();
    private readonly List<Func<PagePool, ITableContainer>> _tableFactories = [];
    private readonly HashSet<uint> _registeredTableIds = [];
    private IStorageDevice? _storageDevice;
    private string? _directoryPath;
    private IDatabaseClock? _clock;
    private IDatabaseRandom? _random;

    /// <summary>
    /// Configures the <see cref="DatabaseOptions"/> used by the resulting <see cref="DatabaseDataSource"/>.
    /// </summary>
    /// <param name="configure">The configuration callback.</param>
    /// <returns>This <see cref="DatabaseDataSourceBuilder"/> instance for chaining.</returns>
    public DatabaseDataSourceBuilder Configure(Action<DatabaseOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_options);
        return this;
    }

    /// <summary>
    /// Configures an OS directory for WAL segments and snapshots.
    /// </summary>
    /// <param name="directoryPath">The target directory path.</param>
    /// <returns>This <see cref="DatabaseDataSourceBuilder"/> instance for chaining.</returns>
    public DatabaseDataSourceBuilder UseDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        _directoryPath = directoryPath;
        _storageDevice = null;
        return this;
    }

    /// <summary>
    /// Configures a custom or simulated <see cref="IStorageDevice"/>.
    /// </summary>
    /// <param name="storageDevice">The storage device.</param>
    /// <returns>This <see cref="DatabaseDataSourceBuilder"/> instance for chaining.</returns>
    public DatabaseDataSourceBuilder UseStorageDevice(IStorageDevice storageDevice)
    {
        ArgumentNullException.ThrowIfNull(storageDevice);
        _storageDevice = storageDevice;
        _directoryPath = null;
        return this;
    }

    /// <summary>
    /// Configures a custom or deterministic <see cref="IDatabaseClock"/>.
    /// </summary>
    /// <param name="clock">The clock implementation.</param>
    /// <returns>This <see cref="DatabaseDataSourceBuilder"/> instance for chaining.</returns>
    public DatabaseDataSourceBuilder UseClock(IDatabaseClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        return this;
    }

    /// <summary>
    /// Configures a custom or deterministic <see cref="IDatabaseRandom"/>.
    /// </summary>
    /// <param name="random">The random implementation.</param>
    /// <returns>This <see cref="DatabaseDataSourceBuilder"/> instance for chaining.</returns>
    public DatabaseDataSourceBuilder UseRandom(IDatabaseRandom random)
    {
        ArgumentNullException.ThrowIfNull(random);
        _random = random;
        return this;
    }

    /// <summary>
    /// Registers a source-generated <see cref="IKeyedTableRow{TSelf, TKey}"/> schema with the database engine.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <returns>This <see cref="DatabaseDataSourceBuilder"/> instance for chaining.</returns>
    public DatabaseDataSourceBuilder RegisterTable<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        uint id = TRow.Schema.Id.Value;
        if (_registeredTableIds.Add(id))
        {
            _tableFactories.Add(static pool => new TableContainer<TKey, TRow>(pool));
        }

        return this;
    }

    /// <summary>
    /// Validates options, recovers any existing snapshot/WAL state, and builds a new <see cref="DatabaseDataSource"/>.
    /// </summary>
    /// <returns>A newly initialized <see cref="DatabaseDataSource"/>.</returns>
    public DatabaseDataSource Build()
    {
        _options.Validate();

        bool ownsStorageDevice = _storageDevice is null;
        IStorageDevice device = _storageDevice
            ?? (_directoryPath is not null ? new FileSystemStorageDevice(_directoryPath) : new InMemoryStorageDevice());
        IDatabaseClock clock = _clock ?? SystemDatabaseClock.Instance;
        IDatabaseRandom random = _random ?? SystemDatabaseRandom.Instance;

        return new DatabaseDataSource(_options, device, ownsStorageDevice, clock, random, _tableFactories);
    }
}
