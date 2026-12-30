// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Runtime.CompilerServices;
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
    bool IsRestrict { get; }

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

    public IOutboundForeignKey<TChildRow> BindNullable<TPrincipalKey, TPrincipalRow>(
        ForeignKeySchema schema,
        ColumnValueSelector<TChildRow, TPrincipalKey?> selector,
        ColumnValueResetter<TChildRow> resetter,
        int dependentIndexOrdinal)
        where TPrincipalKey : struct, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
        where TPrincipalRow : struct, IKeyedTableRow<TPrincipalRow, TPrincipalKey>
    {
        if (!tables.TryGetValue(schema.PrincipalTableId, out ITableStorage? target) ||
            target is not TableStorage<TPrincipalKey, TPrincipalRow> principalStorage)
        {
            throw new InvalidOperationException(
                $"Table '{childStorage.Schema.Name}' declares [ForeignKey] on column '{schema.ColumnName}' referencing '{schema.PrincipalTableName}', which is not registered.");
        }

        BoundNullableForeignKey<TPrincipalKey, TPrincipalRow> bound = new(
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

        public bool IsRestrict => schema.OnDelete == ReferentialAction.Restrict;

        public void ValidateReference(in TChildRow row)
        {
            TPrincipalKey fkValue = selector(in row);
            if ((schema.IsOptional || schema.OnDelete == ReferentialAction.SetDefault) &&
                EqualityComparer<TPrincipalKey>.Default.Equals(fkValue, default))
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

            TChildKey[]? rented = CollectDependentKeys(
                childStorage,
                selector,
                dependentIndexOrdinal,
                principalKey,
                out int count);

            if (rented is null || count == 0)
            {
                return;
            }

            try
            {
                ApplyReferentialAction(
                    schema,
                    childStorage,
                    principalStorage,
                    principalKey,
                    resetter,
                    rented,
                    count,
                    undoLog,
                    changeLog,
                    depth);
            }
            finally
            {
                ArrayPool<TChildKey>.Shared.Return(rented, RuntimeHelpers.IsReferenceOrContainsReferences<TChildKey>());
            }
        }
    }

    private sealed class BoundNullableForeignKey<TPrincipalKey, TPrincipalRow>(
        ForeignKeySchema schema,
        TableStorage<TChildKey, TChildRow> childStorage,
        TableStorage<TPrincipalKey, TPrincipalRow> principalStorage,
        ColumnValueSelector<TChildRow, TPrincipalKey?> selector,
        ColumnValueResetter<TChildRow> resetter,
        int dependentIndexOrdinal) : IOutboundForeignKey<TChildRow>, IInboundForeignKey<TPrincipalKey>
        where TPrincipalKey : struct, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
        where TPrincipalRow : struct, IKeyedTableRow<TPrincipalRow, TPrincipalKey>
    {
        private const int MaxCascadeDepth = 16;

        public bool IsRestrict => schema.OnDelete == ReferentialAction.Restrict;

        public void ValidateReference(in TChildRow row)
        {
            TPrincipalKey? fkValue = selector(in row);
            if (!fkValue.HasValue)
            {
                return;
            }

            if (!principalStorage.ContainsKey(fkValue.Value))
            {
                throw new ForeignKeyConstraintException(
                    $"Foreign key constraint failed on '{childStorage.Schema.Name}.{schema.ColumnName}': principal '{principalStorage.Schema.Name}' key '{fkValue.Value}' does not exist.");
            }
        }

        public void EnforceOnPrincipalDelete(TPrincipalKey principalKey, UndoLog undoLog, ChangeLog changeLog, int depth)
        {
            if (depth > MaxCascadeDepth)
            {
                throw new ForeignKeyConstraintException($"Exceeded maximum foreign key cascade depth ({MaxCascadeDepth}).");
            }

            TChildKey[]? rented = CollectNullableDependentKeys(
                childStorage,
                selector,
                dependentIndexOrdinal,
                principalKey,
                out int count);

            if (rented is null || count == 0)
            {
                return;
            }

            try
            {
                ApplyReferentialAction(
                    schema,
                    childStorage,
                    principalStorage,
                    principalKey,
                    resetter,
                    rented,
                    count,
                    undoLog,
                    changeLog,
                    depth);
            }
            finally
            {
                ArrayPool<TChildKey>.Shared.Return(rented, RuntimeHelpers.IsReferenceOrContainsReferences<TChildKey>());
            }
        }
    }

    private static TChildKey[]? CollectDependentKeys<TPrincipalKey>(
        TableStorage<TChildKey, TChildRow> storage,
        ColumnValueSelector<TChildRow, TPrincipalKey> selector,
        int dependentIndexOrdinal,
        TPrincipalKey principalKey,
        out int count)
        where TPrincipalKey : notnull, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
    {
        TChildKey[]? keys = null;
        count = 0;

        if (dependentIndexOrdinal >= 0 &&
            storage.TryGetTypedIndexByOrdinal(dependentIndexOrdinal, out ITypedTableIndex<TChildRow, TPrincipalKey>? typedIndex) &&
            typedIndex is not null)
        {
            IndexAddressCursor cursor = typedIndex.Seek(principalKey);
            while (cursor.TryGetNext(out RowAddress addr))
            {
                if (storage.TryGetRowAtAddress(addr, out TChildRow row))
                {
                    AppendPooledKey(ref keys, ref count, TChildRow.GetKey(in row));
                }
            }

            return keys;
        }

        foreach (TChildRow row in storage.Scan())
        {
            TPrincipalKey fk = selector(in row);
            if (EqualityComparer<TPrincipalKey>.Default.Equals(fk, principalKey))
            {
                AppendPooledKey(ref keys, ref count, TChildRow.GetKey(in row));
            }
        }

        return keys;
    }

    private static TChildKey[]? CollectNullableDependentKeys<TPrincipalKey>(
        TableStorage<TChildKey, TChildRow> storage,
        ColumnValueSelector<TChildRow, TPrincipalKey?> selector,
        int dependentIndexOrdinal,
        TPrincipalKey principalKey,
        out int count)
        where TPrincipalKey : struct, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
    {
        TChildKey[]? keys = null;
        count = 0;

        if (dependentIndexOrdinal >= 0 &&
            storage.TryGetTypedIndexByOrdinal(dependentIndexOrdinal, out ITypedTableIndex<TChildRow, TPrincipalKey?>? typedIndex) &&
            typedIndex is not null)
        {
            IndexAddressCursor cursor = typedIndex.Seek(principalKey);
            while (cursor.TryGetNext(out RowAddress addr))
            {
                if (storage.TryGetRowAtAddress(addr, out TChildRow row))
                {
                    AppendPooledKey(ref keys, ref count, TChildRow.GetKey(in row));
                }
            }

            return keys;
        }

        foreach (TChildRow row in storage.Scan())
        {
            TPrincipalKey? fk = selector(in row);
            if (fk.HasValue && EqualityComparer<TPrincipalKey>.Default.Equals(fk.Value, principalKey))
            {
                AppendPooledKey(ref keys, ref count, TChildRow.GetKey(in row));
            }
        }

        return keys;
    }

    private static void AppendPooledKey(ref TChildKey[]? buffer, ref int count, TChildKey key)
    {
        if (buffer is null)
        {
            buffer = ArrayPool<TChildKey>.Shared.Rent(8);
        }
        else if (count == buffer.Length)
        {
            TChildKey[] grown = ArrayPool<TChildKey>.Shared.Rent(buffer.Length * 2);
            Array.Copy(buffer, grown, count);
            ArrayPool<TChildKey>.Shared.Return(buffer, RuntimeHelpers.IsReferenceOrContainsReferences<TChildKey>());
            buffer = grown;
        }

        buffer[count++] = key;
    }

    private static void ApplyReferentialAction<TPrincipalKey, TPrincipalRow>(
        ForeignKeySchema schema,
        TableStorage<TChildKey, TChildRow> storage,
        TableStorage<TPrincipalKey, TPrincipalRow> principalStorage,
        TPrincipalKey principalKey,
        ColumnValueResetter<TChildRow> resetter,
        TChildKey[] matchingKeys,
        int count,
        UndoLog undoLog,
        ChangeLog changeLog,
        int depth)
        where TPrincipalKey : notnull, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
        where TPrincipalRow : struct, IKeyedTableRow<TPrincipalRow, TPrincipalKey>
    {
        switch (schema.OnDelete)
        {
            case ReferentialAction.Restrict:
                throw new ForeignKeyConstraintException(
                    $"Cannot delete principal '{principalStorage.Schema.Name}' key '{principalKey}' while '{storage.Schema.Name}.{schema.ColumnName}' references it.");

            case ReferentialAction.Cascade:
                for (int i = 0; i < count; i++)
                {
                    _ = storage.DeleteInternal(matchingKeys[i], undoLog, changeLog, depth + 1);
                }

                break;

            case ReferentialAction.SetDefault:
                for (int i = 0; i < count; i++)
                {
                    if (storage.TryFindByKey(matchingKeys[i], out TChildRow childRow))
                    {
                        resetter(ref childRow);
                        _ = storage.Update(in childRow, undoLog, changeLog);
                    }
                }

                break;

            default:
                throw new ForeignKeyConstraintException($"Unsupported ReferentialAction '{schema.OnDelete}'.");
        }
    }
}
