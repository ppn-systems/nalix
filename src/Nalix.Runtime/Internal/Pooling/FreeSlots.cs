// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using System.Threading;

namespace Nalix.Runtime.Internal.Pooling;

/// <summary>
/// A shared set of at most <see cref="Capacity"/> free objects, for objects that are often taken on one thread and
/// given back on another. It allocates nothing, and an empty or a full set is seen from one read.
/// </summary>
/// <remarks>
/// The slot holds the object and the exchange that empties it decides who gets it. The bit of a slot only says where
/// to look: <see cref="TryPut"/> sets it after it filled the slot and <see cref="Take"/> clears it before it empties
/// the slot, so a filled slot always ends with its bit set. A bit can outlive its object; the next take clears it.
/// </remarks>
/// <typeparam name="T">The type of the objects.</typeparam>
internal sealed class FreeSlots<T> where T : class
{
    /// <summary>The number of objects the set holds at most.</summary>
    public const int Capacity = 32;

    private readonly T?[] _slots = new T?[Capacity];
    private uint _filled;

    /// <summary>Takes a free object out of the set, or returns <see langword="null"/> when it finds none.</summary>
    public T? Take()
    {
        for (uint filled = Volatile.Read(ref _filled); filled != 0; filled &= filled - 1)
        {
            int slot = BitOperations.TrailingZeroCount(filled);
            _ = Interlocked.And(ref _filled, ~(1u << slot));

            T? item = Interlocked.Exchange(ref _slots[slot], null);
            if (item is not null)
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>
    /// Puts <paramref name="item"/> into the set. The caller must not use it any more when this returns
    /// <see langword="true"/>; it returns <see langword="false"/> when the set has no room.
    /// </summary>
    public bool TryPut(T item)
    {
        for (uint empty = ~Volatile.Read(ref _filled); empty != 0; empty &= empty - 1)
        {
            int slot = BitOperations.TrailingZeroCount(empty);
            if (Interlocked.CompareExchange(ref _slots[slot], item, null) is null)
            {
                _ = Interlocked.Or(ref _filled, 1u << slot);
                return true;
            }
        }

        return false;
    }
}
