// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

internal sealed class OrderedLeafBlock<TColumn>
{
    public const int Capacity = 128;

    public readonly TColumn[] Keys = new TColumn[Capacity];
    public readonly AddressBucket[] Buckets = new AddressBucket[Capacity];
    public int Count;

    public TColumn MaxKey => this.Keys[this.Count - 1];
}
