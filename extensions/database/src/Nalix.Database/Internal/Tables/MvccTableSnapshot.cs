// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Storage;

namespace Nalix.Database.Internal.Tables;

internal sealed class MvccTableSnapshot<TRow>(
    TableId tableId,
    MvccPagePin<TRow>[] pins,
    int rowCount) : IMvccTableSnapshot
    where TRow : struct, ITableRow<TRow>
{
    private int _disposed;

    public TableId TableId { get; } = tableId;

    public int RowCount { get; } = rowCount;

    public MvccPagePin<TRow>[] Pins { get; } = pins;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        for (int i = 0; i < this.Pins.Length; i++)
        {
            this.Pins[i].Dispose();
        }
    }
}
