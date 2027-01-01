// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Files;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Security;
using Nalix.Database.Internal.Storage;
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
    private sealed class TableRegistrationBinder : ITableRowBinder<Func<ushort, int, ITableStorage>>
    {
        public static readonly TableRegistrationBinder Instance = new();

        public Func<ushort, int, ITableStorage> Bind<TKey, TRow>()
            where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
            where TRow : struct, IKeyedTableRow<TRow, TKey>
            => static (ordinal, slotCapacity) => new TableStorage<TKey, TRow>(ordinal, slotCapacity);
    }

    private enum StorageMode
    {
        Default = 0,
        DefaultDirectory = 1,
        Directory = 2,
        InMemory = 3,
        VolatileMemory = 4,
        CustomDevice = 5
    }

    private readonly DatabaseOptions _options = new();
    private readonly List<Action<DatabaseOptions>> _configureCallbacks = [];
    private readonly List<Action<DatabaseEncryptionOptions>> _encryptionConfigureCallbacks = [];
    private readonly List<Func<ushort, int, ITableStorage>> _tableFactories = [];
    private readonly HashSet<Type> _registeredRowTypes = [];
    private readonly List<IDatabaseMigration> _migrations = [];
    private DatabaseOptions? _fallbackDefaults;
    private IStorageDevice? _storageDevice;
    private string? _directoryPath;
    private StorageMode _storageMode;
    private Bytes32 _encryptionMasterKey;
    private bool _hasEncryptionKey;
    private bool _hasExplicitSchemaUpgrade;
    private bool _hasExplicitSchemaVersion;
    private TimeProvider _timeProvider = Clock.TimeProvider;

    internal bool HasExplicitSchemaUpgrade => _hasExplicitSchemaUpgrade;

    /// <summary>
    /// Configures engine options such as <see cref="DatabaseOptions.PageSlotCapacity"/>,
    /// <see cref="DatabaseOptions.SyncMode"/>, and WAL buffering.
    /// </summary>
    /// <param name="configure">The options callback.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder Configure(Action<DatabaseOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _configureCallbacks.Add(configure);
        return this;
    }

    /// <summary>
    /// Seeds fallback <see cref="DatabaseOptions"/> defaults from external configuration before user callbacks are applied.
    /// </summary>
    /// <param name="defaults">The fallback configuration defaults.</param>
    /// <returns>This builder instance.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public DatabaseDataSourceBuilder ApplyFallbackDefaults(DatabaseOptions defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        _fallbackDefaults = defaults;
        return this;
    }

    /// <summary>
    /// Configures WAL segments and snapshots to persist inside Nalix's standard <see cref="Directories.DatabaseDirectory"/>.
    /// </summary>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseDefaultDirectory()
    {
        _storageMode = StorageMode.DefaultDirectory;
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
        _storageMode = StorageMode.Directory;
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
        _storageMode = StorageMode.InMemory;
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
        _storageMode = StorageMode.VolatileMemory;
        _directoryPath = null;
        _storageDevice = null;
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
        _storageMode = StorageMode.CustomDevice;
        _directoryPath = null;
        _storageDevice = storageDevice;
        return this;
    }

    /// <summary>
    /// Enables encryption-at-rest using the specified 32-byte <see cref="Bytes32"/> master key and default <see cref="DatabaseEncryptionOptions"/>.
    /// </summary>
    /// <param name="masterKey">The 32-byte master key (KEK).</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseEncryption(Bytes32 masterKey)
    {
        EncryptionKeyGuards.ValidateMasterKey(masterKey);
        _encryptionMasterKey = masterKey;
        _hasEncryptionKey = true;
        return this;
    }

    /// <summary>
    /// Enables encryption-at-rest using the specified 32-byte <see cref="Bytes32"/> master key and encryption configuration callback.
    /// </summary>
    /// <param name="masterKey">The 32-byte master key (KEK).</param>
    /// <param name="configure">The callback to configure <see cref="DatabaseEncryptionOptions"/>.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseEncryption(Bytes32 masterKey, Action<DatabaseEncryptionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _ = this.UseEncryption(masterKey);
        _encryptionConfigureCallbacks.Add(configure);
        return this;
    }

    /// <summary>
    /// Enables encryption-at-rest using the specified 32-byte key span and optional encryption configuration callback.
    /// </summary>
    /// <param name="masterKey">The 32-byte master key span.</param>
    /// <param name="configure">An optional callback to configure <see cref="DatabaseEncryptionOptions"/>.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseEncryption(
        ReadOnlySpan<byte> masterKey,
        Action<DatabaseEncryptionOptions>? configure = null)
    {
        EncryptionKeyGuards.ValidateMasterKey(masterKey);
        _encryptionMasterKey = new Bytes32(masterKey);
        _hasEncryptionKey = true;
        if (configure is not null)
        {
            _encryptionConfigureCallbacks.Add(configure);
        }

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
    /// Enables or disables automatic compatible schema evolution (added <c>[ColumnDefault]</c> columns,
    /// dropped columns, and lossless numeric widening).
    /// </summary>
    /// <param name="enabled">Whether compatible schema upgrades are enabled.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder EnableAutomaticSchemaUpgrade(bool enabled = true)
    {
        _hasExplicitSchemaUpgrade = true;
        _options.AllowAutomaticSchemaUpgrade = enabled;
        return this;
    }

    /// <summary>
    /// Sets the monotonic application schema version (<c>0</c> = unversioned) to guard against opening databases written by newer application versions.
    /// </summary>
    /// <param name="schemaVersion">The non-negative schema version.</param>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder UseSchemaVersion(int schemaVersion)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(schemaVersion);
        _hasExplicitSchemaVersion = true;
        _options.SchemaVersion = schemaVersion;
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
        _hasExplicitSchemaUpgrade = true;
        _options.AllowAutomaticSchemaUpgrade = true;
        _migrations.Add(migration);
        return this;
    }

    /// <summary>
    /// Registers a source-generated table row type without repeating its primary key type parameter.
    /// </summary>
    /// <typeparam name="TRow">The source-generated <c>partial struct</c> row type.</typeparam>
    /// <returns>This builder instance.</returns>
    public DatabaseDataSourceBuilder RegisterTable<TRow>()
        where TRow : struct, ITableRow<TRow>
    {
        if (!_registeredRowTypes.Add(typeof(TRow)))
        {
            return this;
        }

        _tableFactories.Add(TRow.AcceptRowBinder(TableRegistrationBinder.Instance));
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
        => this.BuildCore(deferInitialization: false, rescue: null);

    /// <summary>
    /// Opens a damaged store read-only and returns every row that is still readable together with a report of what was lost.
    /// <para>
    /// This is an explicit, separate recovery path: <see cref="Build"/> still refuses damaged stores. A rescue open never
    /// writes, truncates, renames or deletes a file and does not take the directory lock, so run it on a closed store
    /// (or a copy). A damaged snapshot yields the rows stored in its intact chunks before the damage; damage in the
    /// write-ahead log yields every commit before the first damaged record and nothing after it. The returned
    /// <see cref="DatabaseRescueResult.DataSource"/> rejects all writes, snapshots and checkpoints.
    /// </para>
    /// <para>
    /// A wrong encryption key, an unregistered table or a schema mismatch still fail the open: they are configuration
    /// errors, not damage.
    /// </para>
    /// </summary>
    /// <returns>The read-only recovered view and its <see cref="DatabaseRescueReport"/>.</returns>
    public DatabaseRescueResult OpenRescue()
    {
        DatabaseDataSource dataSource = this.BuildCore(deferInitialization: false, rescue: new RescueRecorder());
        try
        {
            return new DatabaseRescueResult(dataSource, dataSource.CreateRescueReport());
        }
        catch
        {
            dataSource.Dispose();
            throw;
        }
    }
    internal DatabaseDataSource BuildDeferred()
        => this.BuildCore(deferInitialization: true, rescue: null);

    private DatabaseDataSource BuildCore(bool deferInitialization, RescueRecorder? rescue)
    {
        _ = this.RegisterTable<string, MigrationHistoryRow>();
        _ = this.RegisterTable<Abstractions.Primitives.BlobId, StoredFileRow>();
        _ = this.RegisterTable<ulong, Scheduling.ScheduledJobRow>();

        DatabaseOptions resolved = new();
        if (_fallbackDefaults is { } fb)
        {
            resolved.DirectoryPath = fb.DirectoryPath;
            resolved.PageSlotCapacity = fb.PageSlotCapacity;
            resolved.MaxWalSegmentBytes = fb.MaxWalSegmentBytes;
            resolved.WalBufferBytes = fb.WalBufferBytes;
            resolved.SyncMode = fb.SyncMode;
            resolved.WalFlushIntervalMs = fb.WalFlushIntervalMs;
            resolved.AutoCheckpointIntervalSeconds = fb.AutoCheckpointIntervalSeconds;
            resolved.PartitionQueueCapacity = fb.PartitionQueueCapacity;
            resolved.MaxGroupCommitBatchSize = fb.MaxGroupCommitBatchSize;
            resolved.RetainedSnapshotCount = fb.RetainedSnapshotCount;
            resolved.CompressSnapshots = fb.CompressSnapshots;
            resolved.AllowAutomaticSchemaUpgrade = fb.AllowAutomaticSchemaUpgrade;
            resolved.AutoMigrateOnStartup = fb.AutoMigrateOnStartup;
            resolved.CheckpointOnDispose = fb.CheckpointOnDispose;
            resolved.TieredMemoryBudgetBytes = fb.TieredMemoryBudgetBytes;
            resolved.MinResidentPagesPerTieredTable = fb.MinResidentPagesPerTieredTable;
            resolved.VerifyTieredPagesOnOpen = fb.VerifyTieredPagesOnOpen;
            resolved.SchedulerTickIntervalMs = fb.SchedulerTickIntervalMs;
            resolved.SchemaVersion = fb.SchemaVersion;
        }

        for (int i = 0; i < _configureCallbacks.Count; i++)
        {
            _configureCallbacks[i](resolved);
        }

        if (_hasExplicitSchemaUpgrade)
        {
            resolved.AllowAutomaticSchemaUpgrade = _options.AllowAutomaticSchemaUpgrade;
        }

        if (_hasExplicitSchemaVersion)
        {
            resolved.SchemaVersion = _options.SchemaVersion;
        }

        if (_storageMode == StorageMode.VolatileMemory)
        {
            resolved.SyncMode = WalSyncMode.Disabled;
        }

        resolved.Validate();

        if (rescue is not null && resolved.SyncMode == WalSyncMode.Disabled)
        {
            throw new InvalidOperationException("A rescue open needs a write-ahead log; it cannot be used with volatile or WAL-disabled storage.");
        }

        DatabaseEncryptionOptions? encryptionOptions = null;
        if (_hasEncryptionKey)
        {
            encryptionOptions = new DatabaseEncryptionOptions();
            for (int i = 0; i < _encryptionConfigureCallbacks.Count; i++)
            {
                _encryptionConfigureCallbacks[i](encryptionOptions);
            }

            encryptionOptions.Validate();
        }

        bool restrictPermissions = encryptionOptions?.RestrictFilePermissions ?? false;

        IStorageDevice device;
        bool ownsDevice;
        switch (_storageMode)
        {
            case StorageMode.CustomDevice:
                device = _storageDevice!;
                ownsDevice = false;
                break;

            case StorageMode.InMemory:
            case StorageMode.VolatileMemory:
                device = new InMemoryStorageDevice();
                ownsDevice = true;
                break;

            case StorageMode.DefaultDirectory:
                string defaultDir = !string.IsNullOrWhiteSpace(resolved.DirectoryPath)
                    ? resolved.DirectoryPath
                    : Directories.DatabaseDirectory;
                device = CreateFileDevice(defaultDir, restrictPermissions, rescue);
                ownsDevice = true;
                break;

            case StorageMode.Directory:
                device = CreateFileDevice(_directoryPath!, restrictPermissions, rescue);
                ownsDevice = true;
                break;

            case StorageMode.Default:
                if (!string.IsNullOrWhiteSpace(resolved.DirectoryPath))
                {
                    device = CreateFileDevice(resolved.DirectoryPath, restrictPermissions, rescue);
                    ownsDevice = true;
                }
                else
                {
                    device = new InMemoryStorageDevice();
                    ownsDevice = true;
                }
                break;

            default:
                throw new InvalidOperationException($"Unsupported storage mode '{_storageMode}'.");
        }

        if (rescue is not null)
        {
            device = new ReadOnlyStorageDevice(device, ownsDevice);
            ownsDevice = true;
        }

        IDisposable? directoryLock = rescue is null ? DatabaseDataSource.TryAcquireDirectoryLock(device) : null;
        try
        {
            if (_hasEncryptionKey)
            {
                if (device is CipherStorageDevice)
                {
                    throw new DatabaseEncryptionException(
                        DatabaseEncryptionErrorCode.InvalidConfiguration,
                        "Cannot apply UseEncryption(...) on top of a CipherStorageDevice.");
                }

                device = new CipherStorageDevice(device, _encryptionMasterKey, encryptionOptions, ownsDevice, rescue);
                ownsDevice = true;
            }

            DatabaseDataSource dataSource = new(
                resolved,
                device,
                ownsDevice,
                _timeProvider,
                _tableFactories,
                _migrations,
                deferInitialization,
                directoryLock,
                rescue);
            directoryLock = null;
            return dataSource;
        }
        catch
        {
            directoryLock?.Dispose();
            if (ownsDevice)
            {
                device.Dispose();
            }

            throw;
        }
    }

    private static FileSystemStorageDevice CreateFileDevice(string directory, bool restrictPermissions, RescueRecorder? rescue)
    {
        if (rescue is null)
        {
            return new FileSystemStorageDevice(directory, restrictPermissions);
        }

        // A rescue open must not create the directory or change its permissions.
        if (!Directory.Exists(Path.GetFullPath(directory)))
        {
            throw new DirectoryNotFoundException($"Database directory '{directory}' does not exist, so there is nothing to rescue.");
        }

        return new FileSystemStorageDevice(directory, restrictFilePermissions: false);
    }
}
