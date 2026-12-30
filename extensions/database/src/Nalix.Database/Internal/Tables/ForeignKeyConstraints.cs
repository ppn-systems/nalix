// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Transactions;

namespace Nalix.Database.Internal.Tables;

internal interface IOutboundForeignKey<TRow>
    where TRow : struct
{
    void ValidateReference(in TRow row);
}

internal interface IInboundForeignKey<in TPrincipalKey>
{
    void EnforceOnPrincipalDelete(TPrincipalKey principalKey, UndoLog undoLog, ChangeLog changeLog, int depth);
}

internal sealed class ForeignKeyConstraintBinder<TChildKey, TChildRow>(
    TableStorage<TChildKey, TChildRow> childStorage,
    Dictionary<TableId, ITableStorage> tables) : IForeignKeyBinder<TChildRow, IOutboundForeignKey<TChildRow>>
    where TChildKey : notnull, IEquatable<TChildKey>, IComparable<TChildKey>
    where TChildRow : struct, IKeyedTableRow<TChildRow, TChildKey>
{
    public IOutboundForeignKey<TChildRow> Bind<TPrincipalKey, TPrincipalRow>(
        ForeignKeySchema schema,
        ColumnValueSelector<TChildRow, TPrincipalKey> selector,
        ColumnValueResetter<TChildRow> resetter,
        int dependentIndexOrdinal)
        where TPrincipalKey : notnull, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
        where TPrincipalRow : struct, IKeyedTableRow<TPrincipalRow, TPrincipalKey>
    {
        if (!tables.TryGetValue(schema.PrincipalTableId, out ITableStorage? target) ||
            target is not TableStorage<TPrincipalKey, TPrincipalRow> principalStorage)
        {
            throw new InvalidOperationException(
                $"Table '{childStorage.Schema.Name}' declares [ForeignKey] on column '{schema.ColumnName}' referencing '{schema.PrincipalTableName}', which is not registered.");
        }

        BoundForeignKey<TPrincipalKey, TPrincipalRow> bound = new(
            schema,
            childStorage,
            principalStorage,
            selector,
            resetter,
            dependentIndexOrdinal);

        principalStorage.RegisterInboundForeignKey(bound);
        return bound;
    }

    private sealed class BoundForeignKey<TPrincipalKey, TPrincipalRow>(
        ForeignKeySchema schema,
        TableStorage<TChildKey, TChildRow> childStorage,
        TableStorage<TPrincipalKey, TPrincipalRow> principalStorage,
        ColumnValueSelector<TChildRow, TPrincipalKey> selector,
        ColumnValueResetter<TChildRow> resetter,
        int dependentIndexOrdinal) : IOutboundForeignKey<TChildRow>, IInboundForeignKey<TPrincipalKey>
        where TPrincipalKey : notnull, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
        where TPrincipalRow : struct, IKeyedTableRow<TPrincipalRow, TPrincipalKey>
    {
        private const int MaxCascadeDepth = 16;

        public void ValidateReference(in TChildRow row)
        {
            TPrincipalKey fkValue = selector(in row);
            if (schema.IsOptional && EqualityComparer<TPrincipalKey>.Default.Equals(fkValue, default))
            {
                return;
            }

            if (fkValue is null || !principalStorage.ContainsKey(fkValue))
            {
                throw new ForeignKeyConstraintException(
                    $"Foreign key constraint failed on '{childStorage.Schema.Name}.{schema.ColumnName}': principal '{principalStorage.Schema.Name}' key '{fkValue}' does not exist.");
            }
        }

        public void EnforceOnPrincipalDelete(TPrincipalKey principalKey, UndoLog undoLog, ChangeLog changeLog, int depth)
        {
            if (depth > MaxCascadeDepth)
            {
                throw new ForeignKeyConstraintException($"Exceeded maximum foreign key cascade depth ({MaxCascadeDepth}).");
            }

            List<TChildKey>? matchingKeys = this.CollectDependentKeys(principalKey);
            if (matchingKeys is null || matchingKeys.Count == 0)
            {
                return;
            }

            switch (schema.OnDelete)
            {
                case ReferentialAction.Restrict:
                    throw new ForeignKeyConstraintException(
                        $"Cannot delete principal '{principalStorage.Schema.Name}' key '{principalKey}' while '{childStorage.Schema.Name}.{schema.ColumnName}' references it.");

                case ReferentialAction.Cascade:
                    for (int i = 0; i < matchingKeys.Count; i++)
                    {
                        _ = childStorage.DeleteInternal(matchingKeys[i], undoLog, changeLog, depth + 1);
                    }

                    break;

                case ReferentialAction.SetDefault:
                    for (int i = 0; i < matchingKeys.Count; i++)
                    {
                        if (childStorage.TryFindByKey(matchingKeys[i], out TChildRow childRow))
                        {
                            resetter(ref childRow);
                            _ = childStorage.Update(in childRow, undoLog, changeLog);
                        }
                    }

                    break;

                default:
                    throw new ForeignKeyConstraintException($"Unsupported ReferentialAction '{schema.OnDelete}'.");
            }
        }

        private List<TChildKey>? CollectDependentKeys(TPrincipalKey principalKey)
        {
            List<TChildKey>? keys = null;

            if (dependentIndexOrdinal >= 0 &&
                childStorage.TryGetTypedIndexByOrdinal(dependentIndexOrdinal, out ITypedTableIndex<TChildRow, TPrincipalKey>? typedIndex) &&
                typedIndex is not null)
            {
                IndexAddressCursor cursor = typedIndex.Seek(principalKey);
                while (cursor.TryGetNext(out RowAddress addr))
                {
                    if (childStorage.TryGetRowAtAddress(addr, out TChildRow row))
                    {
                        keys ??= [];
                        keys.Add(TChildRow.GetKey(in row));
                    }
                }

                return keys;
            }

            foreach (TChildRow row in childStorage.Scan())
            {
                TPrincipalKey fk = selector(in row);
                if (EqualityComparer<TPrincipalKey>.Default.Equals(fk, principalKey))
                {
                    keys ??= [];
                    keys.Add(TChildRow.GetKey(in row));
                }
            }

            return keys;
        }
    }
}
