// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using System.Runtime.CompilerServices;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Mvcc;

/// <summary>
/// Zero-allocation forward cursor iterating pinned Copy-on-Write slabs in an <see cref="MvccSnapshot"/>.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
public ref struct MvccRowCursor<TRow>
    where TRow : struct
{
    private readonly MvccTableSnapshot<TRow>? _snapshot;
    private int _pinIndex;
    private int _wordIndex;
    private ulong _currentWord;
    private MvccPagePin<TRow> _activePin;
    private TRow _current;

    internal MvccRowCursor(MvccTableSnapshot<TRow> snapshot)
    {
        _snapshot = snapshot;
        _pinIndex = -1;
        _wordIndex = 0;
        _currentWord = 0UL;
        _activePin = default;
        _current = default;
    }

    /// <summary>
    /// Gets the current row at the cursor position.
    /// </summary>
    public readonly TRow Current => _current;

    /// <summary>
    /// Returns this cursor for <c>foreach</c> enumeration without heap allocation.
    /// </summary>
    /// <returns>This cursor.</returns>
    public readonly MvccRowCursor<TRow> GetEnumerator() => this;

    /// <summary>
    /// Advances the cursor to the next row in the MVCC snapshot.
    /// </summary>
    /// <returns><see langword="true"/> if another row is available; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (_snapshot is null)
        {
            return false;
        }

        if (!_snapshot.TryAcquireLease())
        {
            throw new ObjectDisposedException(nameof(MvccSnapshot));
        }

        try
        {
            MvccPagePin<TRow>[] pins = _snapshot.Pins;
            while (true)
            {
                if (_pinIndex >= 0 && this.TryAdvanceInActivePin())
                {
                    return true;
                }

                _pinIndex++;
                if (_pinIndex >= pins.Length)
                {
                    _current = default;
                    return false;
                }

                _activePin = pins[_pinIndex];
                _wordIndex = 0;
                _currentWord = _activePin.WordCount > 0 && _activePin.OccupiedBits is not null
                    ? _activePin.OccupiedBits[0]
                    : 0UL;
            }
        }
        finally
        {
            _snapshot.ReleaseLease();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAdvanceInActivePin()
    {
        ulong[]? bits = _activePin.OccupiedBits;
        CowPageSlab<TRow>? slab = _activePin.Slab;
        if (bits is null || slab is null)
        {
            return false;
        }

        int wordCount = _activePin.WordCount;
        while (_currentWord == 0UL)
        {
            _wordIndex++;
            if (_wordIndex >= wordCount)
            {
                return false;
            }

            _currentWord = bits[_wordIndex];
        }

        int bit = BitOperations.TrailingZeroCount(_currentWord);
        _currentWord &= _currentWord - 1UL;
        int slot = (_wordIndex << 6) + bit;
        if (slot < _activePin.CapacitySlots)
        {
            _current = slab.Slots[slot];
            return true;
        }

        return false;
    }
}
