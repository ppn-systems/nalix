// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Migrations;
using Nalix.Framework.Memory.Pools;

namespace Nalix.Database.Internal.Migrations;

/// <summary>
/// Applies the registered <see cref="IDatabaseMigration"/> steps and keeps their history.
/// </summary>
internal sealed class DatabaseMigrator(DatabaseDataSource dataSource, TimeProvider timeProvider, IReadOnlyList<IDatabaseMigration> migrations)
{
    private readonly List<IDatabaseMigration> _migrations = [.. migrations];

    public bool IsEmpty => _migrations.Count == 0;

    /// <summary>Adds the migrations whose identifier is not registered yet.</summary>
    public void Register(IReadOnlyList<IDatabaseMigration> migrations)
    {
        for (int i = 0; i < migrations.Count; i++)
        {
            string id = migrations[i].MigrationId;
            if (!_migrations.Exists(known => string.Equals(known.MigrationId, id, StringComparison.Ordinal)))
            {
                _migrations.Add(migrations[i]);
            }
        }
    }

    /// <summary>
    /// Applies the pending migrations, each in a transaction of its own. The caller holds the exclusive lock.
    /// </summary>
    /// <returns>The number of migrations applied.</returns>
    public int ApplyPending()
    {
        if (this.IsEmpty)
        {
            return 0;
        }

        if (!dataSource.HasTable(MigrationHistoryRow.Schema.Id))
        {
            throw new InvalidOperationException("MigrationHistoryRow must be registered to execute migrations.");
        }

        int appliedCount = 0;
        for (int i = 0; i < _migrations.Count; i++)
        {
            if (dataSource.ExecuteTransactionCore((_migrations[i], timeProvider), Apply, deferDiskFlush: false, out _))
            {
                appliedCount++;
            }
        }

        return appliedCount;
    }

    public string[] GetPending(ReadOnlySnapshot snapshot)
    {
        List<string> pending = ListPool<string>.Instance.Rent(_migrations.Count);
        try
        {
            for (int i = 0; i < _migrations.Count; i++)
            {
                string id = _migrations[i].MigrationId;
                if (!snapshot.TryFindByKey<string, MigrationHistoryRow>(id, out _))
                {
                    pending.Add(id);
                }
            }

            return [.. pending];
        }
        finally
        {
            ListPool<string>.Instance.Return(pending);
        }
    }

    public static string[] GetApplied(ReadOnlySnapshot snapshot)
    {
        List<MigrationHistoryRow> rows = ListPool<MigrationHistoryRow>.Instance.Rent();
        try
        {
            foreach (MigrationHistoryRow row in snapshot.Scan<string, MigrationHistoryRow>())
            {
                rows.Add(row);
            }

            rows.Sort(static (a, b) =>
            {
                int order = a.AppliedAtUnixMs.CompareTo(b.AppliedAtUnixMs);
                return order != 0 ? order : string.CompareOrdinal(a.MigrationId, b.MigrationId);
            });

            string[] ids = new string[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                ids[i] = rows[i].MigrationId;
            }

            return ids;
        }
        finally
        {
            ListPool<MigrationHistoryRow>.Instance.Return(rows);
        }
    }

    private static bool Apply(DatabaseTransaction transaction, (IDatabaseMigration Migration, TimeProvider Clock) state)
    {
        TableSet<string, MigrationHistoryRow> history = transaction.Table<string, MigrationHistoryRow>();
        if (history.ContainsKey(state.Migration.MigrationId))
        {
            return false;
        }

        state.Migration.Up(transaction);
        _ = history.Insert(new MigrationHistoryRow
        {
            MigrationId = state.Migration.MigrationId,
            AppliedAtUnixMs = state.Clock.GetUtcNow().ToUnixTimeMilliseconds(),
            Description = state.Migration.Description
        });
        return true;
    }
}
