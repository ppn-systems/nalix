// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Migrations;

namespace Nalix.Database;

/// <summary>
/// Configures initial seed data and <see cref="IDatabaseMigration"/> steps during <see cref="DatabaseContext.OnModelCreating"/>.
/// </summary>
public sealed class DatabaseModelBuilder
{
    private readonly List<Action<DatabaseTransaction>> _seedActions = [];
    private readonly List<IDatabaseMigration> _migrations = [];

    internal IReadOnlyList<IDatabaseMigration> Migrations => _migrations;

    /// <summary>
    /// Registers an idempotent seed row inserted on startup when its primary key does not already exist.
    /// </summary>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="seedRow">The seed row to insert if absent.</param>
    /// <returns>This model builder instance.</returns>
    public DatabaseModelBuilder Seed<TRow>(in TRow seedRow)
        where TRow : struct, ITableRow<TRow>
    {
        TRow captured = seedRow;
        _seedActions.Add(tx => tx.SeedIfAbsent(in captured));
        return this;
    }

    /// <summary>
    /// Registers an idempotent seed row inserted on startup when its primary key does not already exist.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <param name="seedRow">The seed row to insert if absent.</param>
    /// <returns>This model builder instance.</returns>
    public DatabaseModelBuilder Seed<TKey, TRow>(in TRow seedRow)
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
    {
        TRow captured = seedRow;
        _seedActions.Add(tx =>
        {
            TableSet<TKey, TRow> table = tx.Table<TKey, TRow>();
            TKey key = TRow.GetKey(in captured);
            if (!table.ContainsKey(key))
            {
                _ = table.Insert(captured);
            }
        });

        return this;
    }

    /// <summary>
    /// Registers an <see cref="IDatabaseMigration"/> step to execute on startup.
    /// </summary>
    /// <typeparam name="TMigration">The migration type.</typeparam>
    /// <returns>This model builder instance.</returns>
    public DatabaseModelBuilder AddMigration<TMigration>()
        where TMigration : IDatabaseMigration, new()
        => this.AddMigration(new TMigration());

    /// <summary>
    /// Registers an <see cref="IDatabaseMigration"/> step to execute on startup.
    /// </summary>
    /// <param name="migration">The migration instance.</param>
    /// <returns>This model builder instance.</returns>
    public DatabaseModelBuilder AddMigration(IDatabaseMigration migration)
    {
        ArgumentNullException.ThrowIfNull(migration);
        _migrations.Add(migration);
        return this;
    }

    internal void ApplyTo(DatabaseDataSource dataSource)
    {
        if (_migrations.Count > 0)
        {
            dataSource.ConfigurePreRecoveryMigrations(_migrations, enableAutomaticSchemaUpgrade: false);
            if (dataSource.Options.AutoMigrateOnStartup)
            {
                _ = dataSource.Migrate();
            }
        }

        this.ApplySeeds(dataSource);
    }

    internal void ApplySeeds(DatabaseDataSource dataSource)
    {
        if (_seedActions.Count > 0)
        {
            _ = dataSource.ExecuteTransaction(_seedActions, static (tx, actions) =>
            {
                for (int i = 0; i < actions.Count; i++)
                {
                    actions[i](tx);
                }
            });
        }
    }
}
