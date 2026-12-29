// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Indexing;

/// <summary>
/// Maps primary keys directly to physical <see cref="RowAddress"/> slots in O(1) average time.
/// </summary>
/// <typeparam name="TKey">The primary key type.</typeparam>
internal sealed class PrimaryHashIndex<TKey>
    where TKey : notnull, IEquatable<TKey>
{
    private readonly Dictionary<TKey, RowAddress> _map = new();

    public int Count => _map.Count;

    public bool TryGet(TKey key, out RowAddress address) => _map.TryGetValue(key, out address);

    public bool Contains(TKey key) => _map.ContainsKey(key);

    public bool TryAdd(TKey key, RowAddress address) => _map.TryAdd(key, address);

    public void Set(TKey key, RowAddress address) => _map[key] = address;

    public bool Remove(TKey key) => _map.Remove(key);

    public void Clear() => _map.Clear();
}
