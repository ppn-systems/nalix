// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Security;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Hosting.Execution;
using Nalix.Database.Options;

namespace Nalix.Database.Hosting;

/// <summary>
/// Configures tables, commands, procedures, and security policies for hosted <c>Nalix.Database</c> services.
/// </summary>
public sealed class DatabaseHostBuilder
{
    internal DatabaseDataSourceBuilder DataSourceBuilder { get; } = new();
    internal CommandRegistry CommandRegistry { get; } = new();
    internal PermissionLevel MinimumPermissionLevel { get; private set; } = PermissionLevel.NONE;
    internal bool RequireEncryption { get; private set; }

    /// <summary>
    /// Configures engine options on the underlying <see cref="DatabaseDataSourceBuilder"/>.
    /// </summary>
    public DatabaseHostBuilder ConfigureOptions(Action<DatabaseOptions> configure)
    {
        _ = this.DataSourceBuilder.Configure(configure);
        return this;
    }

    /// <summary>
    /// Configures an OS directory for WAL segments and snapshots.
    /// </summary>
    public DatabaseHostBuilder UseDirectory(string directoryPath)
    {
        _ = this.DataSourceBuilder.UseDirectory(directoryPath);
        return this;
    }

    /// <summary>
    /// Configures a custom or simulated <see cref="IStorageDevice"/>.
    /// </summary>
    public DatabaseHostBuilder UseStorageDevice(IStorageDevice storageDevice)
    {
        _ = this.DataSourceBuilder.UseStorageDevice(storageDevice);
        return this;
    }

    /// <summary>
    /// Registers a source-generated table row schema with the hosted database.
    /// </summary>
    public DatabaseHostBuilder RegisterTable<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        _ = this.DataSourceBuilder.RegisterTable<TKey, TRow>();
        return this;
    }

    /// <summary>
    /// Registers a named transactional <c>[Command]</c> handler.
    /// </summary>
    public DatabaseHostBuilder RegisterCommand(
        string name,
        Func<DatabaseTransaction, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> handler)
    {
        this.CommandRegistry.RegisterCommand(name, handler);
        return this;
    }

    /// <summary>
    /// Registers a named asynchronous <c>[Procedure]</c> handler.
    /// </summary>
    public DatabaseHostBuilder RegisterProcedure(
        string name,
        Func<ProcedureContext, ReadOnlyMemory<byte>, ValueTask<ReadOnlyMemory<byte>>> handler)
    {
        this.CommandRegistry.RegisterProcedure(name, handler);
        return this;
    }

    /// <summary>
    /// Sets the minimum connection permission level and encryption requirement for database endpoints.
    /// </summary>
    public DatabaseHostBuilder RequireAccess(PermissionLevel minimumPermissionLevel, bool requireEncryption = false)
    {
        this.MinimumPermissionLevel = minimumPermissionLevel;
        this.RequireEncryption = requireEncryption;
        return this;
    }
}
