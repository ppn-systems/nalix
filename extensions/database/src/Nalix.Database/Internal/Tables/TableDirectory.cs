// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Fast open-addressed <see cref="TableId"/> lookup directory with zero hashing overhead on hot snapshot and transaction paths.
/// </summary>
internal sealed class TableDirectory
{
    private readonly struct Slot(uint tableId, ITableStorage storage)
    {
        public readonly uint TableId = tableId;
        public readonly ITableStorage Storage = storage;
    }

    private readonly Slot[] _slots;
    private readonly int _mask;
    private readonly Dictionary<TableId, ITableStorage> _map;

    public Dictionary<TableId, ITableStorage> AsDictionary => _map;

    public TableDirectory(IReadOnlyList<ITableStorage> tables)
    {
        _map = new Dictionary<TableId, ITableStorage>(tables.Count);
        int capacity = Math.Max(8, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, tables.Count * 2)));
        _slots = new Slot[capacity];
        _mask = capacity - 1;

        for (int i = 0; i < tables.Count; i++)
        {
            ITableStorage table = tables[i];
            TableId id = table.Schema.Id;
            _map.Add(id, table);

            int idx = (int)id.Value & _mask;
            while (_slots[idx].Storage is not null)
            {
                idx = (idx + 1) & _mask;
            }

            _slots[idx] = new Slot(id.Value, table);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsKey(TableId tableId)
        => this.TryGetValue(tableId, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(TableId tableId, [NotNullWhen(true)] out ITableStorage? storage)
    {
        uint target = tableId.Value;
        int idx = (int)target & _mask;
        while (true)
        {
            ref readonly Slot slot = ref _slots[idx];
            ITableStorage? candidate = slot.Storage;
            if (candidate is null)
            {
                storage = null;
                return false;
            }

            if (slot.TableId == target)
            {
                storage = candidate;
                return true;
            }

            idx = (idx + 1) & _mask;
        }
    }

    public void Clear()
    {
        Array.Clear(_slots);
        _map.Clear();
    }
}
