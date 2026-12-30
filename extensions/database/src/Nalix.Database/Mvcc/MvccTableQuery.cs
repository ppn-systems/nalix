// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Collections;
using Nalix.Database.Queries;

namespace Nalix.Database.Mvcc;

/// <summary>
/// Zero-allocation fluent query pipeline operating over a lock-free <see cref="MvccSnapshot"/>.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
public ref struct MvccTableQuery<TRow>
    where TRow : struct
{
    private MvccRowCursor<TRow> _cursor;
    private RowPredicate<TRow>? _predicate0;
    private RowPredicate<TRow>? _predicate1;
    private int _skip;
    private int _take;
    private int _yielded;
    private TRow _current;

    internal MvccTableQuery(MvccRowCursor<TRow> cursor)
    {
        _cursor = cursor;
        _predicate0 = null;
        _predicate1 = null;
        _skip = 0;
        _take = int.MaxValue;
        _yielded = 0;
        _current = default;
    }

    /// <summary>
    /// Gets the current matching row.
    /// </summary>
    public readonly TRow Current => _current;

    /// <summary>
    /// Returns this query for <c>foreach</c> enumeration without heap allocation.
    /// </summary>
    /// <returns>This query.</returns>
    public readonly MvccTableQuery<TRow> GetEnumerator() => this;

    /// <summary>
    /// Applies a filter predicate to matching rows.
    /// </summary>
    /// <param name="predicate">The row filter predicate.</param>
    /// <returns>A new <see cref="MvccTableQuery{TRow}"/> with the predicate applied.</returns>
    public readonly MvccTableQuery<TRow> Where(RowPredicate<TRow> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        MvccTableQuery<TRow> copy = this;
        QueryPredicateHelper.AppendRowPredicate(ref copy._predicate0, ref copy._predicate1, predicate);
        return copy;
    }

    /// <summary>
    /// Skips the first <paramref name="count"/> matching rows.
    /// </summary>
    /// <param name="count">The number of rows to skip.</param>
    /// <returns>A new <see cref="MvccTableQuery{TRow}"/> with the skip applied.</returns>
    public readonly MvccTableQuery<TRow> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        MvccTableQuery<TRow> copy = this;
        copy._skip = int.MaxValue - copy._skip < count ? int.MaxValue : copy._skip + count;
        return copy;
    }

    /// <summary>
    /// Limits the query to at most <paramref name="count"/> rows.
    /// </summary>
    /// <param name="count">The maximum number of rows to yield.</param>
    /// <returns>A new <see cref="MvccTableQuery{TRow}"/> with the limit applied.</returns>
    public readonly MvccTableQuery<TRow> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        MvccTableQuery<TRow> copy = this;
        copy._take = Math.Min(copy._take, count);
        return copy;
    }

    /// <summary>
    /// Advances the query to the next matching row.
    /// </summary>
    /// <returns><see langword="true"/> if a row was yielded; otherwise, <see langword="false"/>.</returns>
    public bool MoveNext()
    {
        if (_yielded >= _take)
        {
            return false;
        }

        while (_cursor.MoveNext())
        {
            TRow candidate = _cursor.Current;
            if (!QueryPredicateHelper.Matches(in candidate, _predicate0, _predicate1))
            {
                continue;
            }

            if (_skip > 0)
            {
                _skip--;
                continue;
            }

            _current = candidate;
            _yielded++;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Counts the number of rows matched by the query.
    /// </summary>
    /// <returns>The matching row count.</returns>
    public int Count()
    {
        int total = 0;
        while (this.MoveNext())
        {
            total++;
        }

        return total;
    }

    /// <summary>
    /// Materializes all matching rows into a <see cref="List{T}"/>.
    /// </summary>
    /// <returns>A list containing all matching rows.</returns>
    public List<TRow> ToList()
    {
        List<TRow> list = [];
        while (this.MoveNext())
        {
            list.Add(_current);
        }

        return list;
    }

    /// <summary>
    /// Materializes all matching rows into a newly allocated array.
    /// </summary>
    /// <returns>An array containing all matching rows.</returns>
    public TRow[] ToArray()
    {
        PooledValueBuffer<TRow> buffer = new(0);
        try
        {
            while (this.MoveNext())
            {
                buffer.Add(in _current);
            }

            return buffer.ToArray();
        }
        finally
        {
            buffer.Dispose();
        }
    }
}
