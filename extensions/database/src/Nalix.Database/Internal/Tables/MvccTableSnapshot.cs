// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Storage;

namespace Nalix.Database.Internal.Tables;

internal sealed class MvccTableSnapshot<TRow>(
    TableId tableId,
    MvccPagePin<TRow>[] pins,
    int rowCount) : IMvccTableSnapshot
    where TRow : struct
{
    private int _activeLeases = 1;
    private int _disposed;

    public TableId TableId { get; } = tableId;

    public int RowCount { get; } = rowCount;

    public MvccPagePin<TRow>[] Pins { get; } = pins;

    public bool TryAcquireLease()
    {
        while (true)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            int current = Volatile.Read(ref _activeLeases);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _activeLeases, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void ReleaseLease()
    {
        if (Interlocked.Decrement(ref _activeLeases) == 0)
        {
            for (int i = 0; i < this.Pins.Length; i++)
            {
                this.Pins[i].Release();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            this.ReleaseLease();
        }
    }
}
