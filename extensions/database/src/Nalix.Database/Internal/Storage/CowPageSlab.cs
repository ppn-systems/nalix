// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace Nalix.Database.Internal.Storage;

/// <summary>A slot array that goes back to the pool once its last reference is released.</summary>
internal interface IPooledSlots
{
    void Release();
}

internal sealed class CowPageSlab<TRow>(TRow[] slots) : IPooledSlots
    where TRow : struct
{
    private int _refCount = 1;

    public TRow[] Slots { get; } = slots;

    public bool IsShared => Volatile.Read(ref _refCount) > 1;

    public void AddRef() => _ = Interlocked.Increment(ref _refCount);

    public void Release()
    {
        int remaining = Interlocked.Decrement(ref _refCount);
        if (remaining < 0)
        {
            _ = Interlocked.Increment(ref _refCount);
            return;
        }

        if (remaining != 0)
        {
            return;
        }

        ArrayPool<TRow>.Shared.Return(
            this.Slots,
            clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
    }
}
