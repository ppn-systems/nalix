// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Collections;

namespace Nalix.Database.Queries;

/// <summary>
/// Zero-allocation fluent query pipeline over an ordered index key range.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TColumn">The ordered key type.</typeparam>
public ref struct RangeQuery<TRow, TColumn>
    where TRow : struct
{
    private RangeRowCursor<TRow, TColumn> _cursor;
    private RowPredicate<TRow>? _predicate0;
    private RowPredicate<TRow>? _predicate1;
    private int _skip;
    private int _take;
    private int _yielded;
    private TRow _current;

    internal RangeQuery(RangeRowCursor<TRow, TColumn> cursor)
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
    /// Gets the current row in the query iteration.
    /// </summary>
    public readonly TRow Current => _current;

    /// <summary>
    /// Returns this query for <c>foreach</c> enumeration without heap allocation.
    /// </summary>
    /// <returns>This query.</returns>
    public readonly RangeQuery<TRow, TColumn> GetEnumerator() => this;

    /// <summary>
    /// Applies an additional filter predicate to matching rows.
    /// </summary>
    /// <param name="predicate">The row filter predicate.</param>
    /// <returns>A new <see cref="RangeQuery{TRow, TColumn}"/> with the predicate applied.</returns>
    public readonly RangeQuery<TRow, TColumn> Where(RowPredicate<TRow> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        RangeQuery<TRow, TColumn> copy = this;
        QueryPredicateHelper.AppendRowPredicate(ref copy._predicate0, ref copy._predicate1, predicate);
        return copy;
    }

    /// <summary>
    /// Transitions to a stateful query pipeline using caller-supplied <paramref name="state"/> without closure allocation.
    /// </summary>
    public readonly StatefulRangeQuery<TRow, TColumn, TState> Where<TState>(TState state, StatefulRowPredicate<TRow, TState> predicate)
        => new(_cursor, state, predicate, _predicate0, _predicate1, _skip, _take, _yielded);

    /// <summary>
    /// Skips the first <paramref name="count"/> matching rows.
    /// </summary>
    /// <param name="count">The number of rows to skip.</param>
    /// <returns>A new <see cref="RangeQuery{TRow, TColumn}"/> with the skip applied.</returns>
    public readonly RangeQuery<TRow, TColumn> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        RangeQuery<TRow, TColumn> copy = this;
        copy._skip = int.MaxValue - copy._skip < count ? int.MaxValue : copy._skip + count;
        return copy;
    }

    /// <summary>
    /// Limits the query to at most <paramref name="count"/> rows.
    /// </summary>
    /// <param name="count">The maximum number of rows to yield.</param>
    /// <returns>A new <see cref="RangeQuery{TRow, TColumn}"/> with the limit applied.</returns>
    public readonly RangeQuery<TRow, TColumn> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        RangeQuery<TRow, TColumn> copy = this;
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

    /// <summary>Determines whether at least one row matches the query.</summary>
    public bool Any() => this.MoveNext();

    /// <summary>Counts the number of rows matched by the query.</summary>
    public int Count()
    {
        int total = 0;
        while (this.MoveNext())
        {
            total++;
        }

        return total;
    }

    /// <summary>Attempts to retrieve the first matching row.</summary>
    public bool TryFirst(out TRow row)
    {
        if (this.MoveNext())
        {
            row = _current;
            return true;
        }

        row = default;
        return false;
    }

    /// <summary>Returns the first matching row, or <c>default</c> if none matched.</summary>
    public TRow FirstOrDefault() => this.MoveNext() ? _current : default;

    /// <summary>Attempts to retrieve the single matching row.</summary>
    public bool TrySingle(out TRow row)
    {
        if (!this.MoveNext())
        {
            row = default;
            return false;
        }

        TRow single = _current;
        if (this.MoveNext())
        {
            row = default;
            return false;
        }

        row = single;
        return true;
    }

    /// <summary>Copies up to <paramref name="destination"/> length matching rows into <paramref name="destination"/>.</summary>
    public int CopyTo(Span<TRow> destination)
    {
        int written = 0;
        while (written < destination.Length && this.MoveNext())
        {
            destination[written++] = _current;
        }

        return written;
    }

    /// <summary>Materializes all matching rows into a <see cref="List{T}"/>.</summary>
    public List<TRow> ToList()
    {
        List<TRow> list = [];
        while (this.MoveNext())
        {
            list.Add(_current);
        }

        return list;
    }

    /// <summary>Materializes all matching rows into a newly allocated array.</summary>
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
