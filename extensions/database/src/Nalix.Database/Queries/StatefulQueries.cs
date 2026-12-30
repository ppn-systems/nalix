// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Queries;

/// <summary>
/// Zero-allocation fluent query pipeline scanning a table with caller-supplied state and zero closure allocation.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TState">The caller state type.</typeparam>
public ref struct StatefulTableQuery<TRow, TState>
    where TRow : struct
{
    private TableRowCursor<TRow> _cursor;
    private readonly TState _state;
    private readonly StatefulRowPredicate<TRow, TState>? _statePredicate0;
    private StatefulRowPredicate<TRow, TState>? _statePredicate1;
    private RowPredicate<TRow>? _rowPredicate0;
    private RowPredicate<TRow>? _rowPredicate1;
    private int _skip;
    private int _take;
    private int _yielded;
    private TRow _current;

    internal StatefulTableQuery(
        TableRowCursor<TRow> cursor,
        TState state,
        StatefulRowPredicate<TRow, TState> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _cursor = cursor;
        _state = state;
        _statePredicate0 = predicate;
        _statePredicate1 = null;
        _rowPredicate0 = null;
        _rowPredicate1 = null;
        _skip = 0;
        _take = int.MaxValue;
        _yielded = 0;
        _current = default;
    }

    internal StatefulTableQuery(
        TableRowCursor<TRow> cursor,
        TState state,
        StatefulRowPredicate<TRow, TState> statePredicate,
        RowPredicate<TRow>? rowPredicate0,
        RowPredicate<TRow>? rowPredicate1,
        int skip,
        int take,
        int yielded)
    {
        ArgumentNullException.ThrowIfNull(statePredicate);
        _cursor = cursor;
        _state = state;
        _statePredicate0 = statePredicate;
        _statePredicate1 = null;
        _rowPredicate0 = rowPredicate0;
        _rowPredicate1 = rowPredicate1;
        _skip = skip;
        _take = take;
        _yielded = yielded;
        _current = default;
    }

    /// <summary>Gets the current row in the query iteration.</summary>
    public readonly TRow Current => _current;

    /// <summary>Returns this query for <c>foreach</c> enumeration without heap allocation.</summary>
    public readonly StatefulTableQuery<TRow, TState> GetEnumerator() => this;

    /// <summary>Applies an additional stateful filter predicate without closure allocation.</summary>
    public readonly StatefulTableQuery<TRow, TState> Where(StatefulRowPredicate<TRow, TState> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        StatefulTableQuery<TRow, TState> copy = this;
        if (copy._statePredicate1 is null)
        {
            copy._statePredicate1 = predicate;
        }
        else
        {
            StatefulRowPredicate<TRow, TState> prev = copy._statePredicate1;
            copy._statePredicate1 = (in row, s) => prev(in row, s) && predicate(in row, s);
        }

        return copy;
    }

    /// <summary>Applies an additional stateless filter predicate.</summary>
    public readonly StatefulTableQuery<TRow, TState> Where(RowPredicate<TRow> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        StatefulTableQuery<TRow, TState> copy = this;
        if (copy._rowPredicate0 is null)
        {
            copy._rowPredicate0 = predicate;
        }
        else if (copy._rowPredicate1 is null)
        {
            copy._rowPredicate1 = predicate;
        }
        else
        {
            RowPredicate<TRow> prev = copy._rowPredicate1;
            copy._rowPredicate1 = (in r) => prev(in r) && predicate(in r);
        }

        return copy;
    }

    /// <summary>Skips the first <paramref name="count"/> matching rows.</summary>
    public readonly StatefulTableQuery<TRow, TState> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        StatefulTableQuery<TRow, TState> copy = this;
        copy._skip += count;
        return copy;
    }

    /// <summary>Limits the query to at most <paramref name="count"/> rows.</summary>
    public readonly StatefulTableQuery<TRow, TState> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        StatefulTableQuery<TRow, TState> copy = this;
        copy._take = Math.Min(copy._take, count);
        return copy;
    }

    /// <summary>Advances the query to the next matching row.</summary>
    public bool MoveNext()
    {
        if (_yielded >= _take)
        {
            return false;
        }

        while (_cursor.MoveNext())
        {
            TRow candidate = _cursor.Current;
            if ((_rowPredicate0 is not null && !_rowPredicate0(in candidate)) ||
                (_rowPredicate1 is not null && !_rowPredicate1(in candidate)) ||
                (_statePredicate0 is not null && !_statePredicate0(in candidate, _state)) ||
                (_statePredicate1 is not null && !_statePredicate1(in candidate, _state)))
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
    public TRow[] ToArray() => this.ToList().ToArray();
}

/// <summary>
/// Zero-allocation fluent query pipeline over a secondary index with caller-supplied state and zero closure allocation.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TState">The caller state type.</typeparam>
public ref struct StatefulIndexQuery<TRow, TState>
    where TRow : struct
{
    private IndexRowCursor<TRow> _cursor;
    private readonly TState _state;
    private readonly StatefulRowPredicate<TRow, TState>? _statePredicate0;
    private StatefulRowPredicate<TRow, TState>? _statePredicate1;
    private readonly RowPredicate<TRow>? _rowPredicate0;
    private readonly RowPredicate<TRow>? _rowPredicate1;
    private int _skip;
    private int _take;
    private int _yielded;
    private TRow _current;

    internal StatefulIndexQuery(
        IndexRowCursor<TRow> cursor,
        TState state,
        StatefulRowPredicate<TRow, TState> statePredicate,
        RowPredicate<TRow>? rowPredicate0,
        RowPredicate<TRow>? rowPredicate1,
        int skip,
        int take,
        int yielded)
    {
        ArgumentNullException.ThrowIfNull(statePredicate);
        _cursor = cursor;
        _state = state;
        _statePredicate0 = statePredicate;
        _statePredicate1 = null;
        _rowPredicate0 = rowPredicate0;
        _rowPredicate1 = rowPredicate1;
        _skip = skip;
        _take = take;
        _yielded = yielded;
        _current = default;
    }

    /// <summary>Gets the current row in the query iteration.</summary>
    public readonly TRow Current => _current;

    /// <summary>Returns this query for <c>foreach</c> enumeration without heap allocation.</summary>
    public readonly StatefulIndexQuery<TRow, TState> GetEnumerator() => this;

    /// <summary>Applies an additional stateful filter predicate without closure allocation.</summary>
    public readonly StatefulIndexQuery<TRow, TState> Where(StatefulRowPredicate<TRow, TState> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        StatefulIndexQuery<TRow, TState> copy = this;
        if (copy._statePredicate1 is null)
        {
            copy._statePredicate1 = predicate;
        }
        else
        {
            StatefulRowPredicate<TRow, TState> prev = copy._statePredicate1;
            copy._statePredicate1 = (in row, s) => prev(in row, s) && predicate(in row, s);
        }

        return copy;
    }

    /// <summary>Skips the first <paramref name="count"/> matching rows.</summary>
    public readonly StatefulIndexQuery<TRow, TState> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        StatefulIndexQuery<TRow, TState> copy = this;
        copy._skip += count;
        return copy;
    }

    /// <summary>Limits the query to at most <paramref name="count"/> rows.</summary>
    public readonly StatefulIndexQuery<TRow, TState> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        StatefulIndexQuery<TRow, TState> copy = this;
        copy._take = Math.Min(copy._take, count);
        return copy;
    }

    /// <summary>Advances the query to the next matching row.</summary>
    public bool MoveNext()
    {
        if (_yielded >= _take)
        {
            return false;
        }

        while (_cursor.MoveNext())
        {
            TRow candidate = _cursor.Current;
            if ((_rowPredicate0 is not null && !_rowPredicate0(in candidate)) ||
                (_rowPredicate1 is not null && !_rowPredicate1(in candidate)) ||
                (_statePredicate0 is not null && !_statePredicate0(in candidate, _state)) ||
                (_statePredicate1 is not null && !_statePredicate1(in candidate, _state)))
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
    public TRow[] ToArray() => this.ToList().ToArray();
}

/// <summary>
/// Zero-allocation fluent query pipeline over an ordered index range with caller-supplied state and zero closure allocation.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TColumn">The ordered key type.</typeparam>
/// <typeparam name="TState">The caller state type.</typeparam>
public ref struct StatefulRangeQuery<TRow, TColumn, TState>
    where TRow : struct
{
    private RangeRowCursor<TRow, TColumn> _cursor;
    private readonly TState _state;
    private readonly StatefulRowPredicate<TRow, TState>? _statePredicate0;
    private StatefulRowPredicate<TRow, TState>? _statePredicate1;
    private readonly RowPredicate<TRow>? _rowPredicate0;
    private readonly RowPredicate<TRow>? _rowPredicate1;
    private int _skip;
    private int _take;
    private int _yielded;
    private TRow _current;

    internal StatefulRangeQuery(
        RangeRowCursor<TRow, TColumn> cursor,
        TState state,
        StatefulRowPredicate<TRow, TState> statePredicate,
        RowPredicate<TRow>? rowPredicate0,
        RowPredicate<TRow>? rowPredicate1,
        int skip,
        int take,
        int yielded)
    {
        ArgumentNullException.ThrowIfNull(statePredicate);
        _cursor = cursor;
        _state = state;
        _statePredicate0 = statePredicate;
        _statePredicate1 = null;
        _rowPredicate0 = rowPredicate0;
        _rowPredicate1 = rowPredicate1;
        _skip = skip;
        _take = take;
        _yielded = yielded;
        _current = default;
    }

    /// <summary>Gets the current row in the query iteration.</summary>
    public readonly TRow Current => _current;

    /// <summary>Returns this query for <c>foreach</c> enumeration without heap allocation.</summary>
    public readonly StatefulRangeQuery<TRow, TColumn, TState> GetEnumerator() => this;

    /// <summary>Applies an additional stateful filter predicate without closure allocation.</summary>
    public readonly StatefulRangeQuery<TRow, TColumn, TState> Where(StatefulRowPredicate<TRow, TState> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        StatefulRangeQuery<TRow, TColumn, TState> copy = this;
        if (copy._statePredicate1 is null)
        {
            copy._statePredicate1 = predicate;
        }
        else
        {
            StatefulRowPredicate<TRow, TState> prev = copy._statePredicate1;
            copy._statePredicate1 = (in row, s) => prev(in row, s) && predicate(in row, s);
        }

        return copy;
    }

    /// <summary>Skips the first <paramref name="count"/> matching rows.</summary>
    public readonly StatefulRangeQuery<TRow, TColumn, TState> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        StatefulRangeQuery<TRow, TColumn, TState> copy = this;
        copy._skip += count;
        return copy;
    }

    /// <summary>Limits the query to at most <paramref name="count"/> rows.</summary>
    public readonly StatefulRangeQuery<TRow, TColumn, TState> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        StatefulRangeQuery<TRow, TColumn, TState> copy = this;
        copy._take = Math.Min(copy._take, count);
        return copy;
    }

    /// <summary>Advances the query to the next matching row.</summary>
    public bool MoveNext()
    {
        if (_yielded >= _take)
        {
            return false;
        }

        while (_cursor.MoveNext())
        {
            TRow candidate = _cursor.Current;
            if ((_rowPredicate0 is not null && !_rowPredicate0(in candidate)) ||
                (_rowPredicate1 is not null && !_rowPredicate1(in candidate)) ||
                (_statePredicate0 is not null && !_statePredicate0(in candidate, _state)) ||
                (_statePredicate1 is not null && !_statePredicate1(in candidate, _state)))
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
    public TRow[] ToArray() => this.ToList().ToArray();
}
