// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using Nalix.Abstractions;

namespace Nalix.Framework.Memory.Internal.PoolTypes;

/// <summary>
/// A fast, lock-free, zero-allocation thread-local cache slot for a specific poolable type.
/// </summary>
/// <typeparam name="T">The poolable type.</typeparam>
internal static class ThreadLocalCache<T> where T : IPoolable
{
    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "<Pending>")]
    private static T? t_value;

    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "<Pending>")]
    private static object? t_owner;

    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "<Pending>")]
    private static int t_generation;

    /// <summary>
    /// Tries to pop the cached instance for the current thread.
    /// </summary>
    /// <param name="owner">The pool that owns the slot.</param>
    /// <param name="generation">The owner's current clear generation for this type.</param>
    /// <returns>
    /// The cached instance, or <see langword="null"/> when the slot is empty, belongs to another pool,
    /// or was filled before the pool was cleared (that stale instance is dropped).
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T? TryPop(object owner, int generation)
    {
        T? val = t_value;
        if (val != null && ReferenceEquals(t_owner, owner))
        {
            t_value = default;
            t_owner = null;
            return t_generation == generation ? val : default;
        }
        return default;
    }

    /// <summary>
    /// Tries to push an instance to the thread-local cache slot.
    /// </summary>
    /// <param name="owner">The pool that owns the slot.</param>
    /// <param name="obj">The instance to cache.</param>
    /// <param name="generation">The owner's current clear generation for this type.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryPush(object owner, T obj, int generation)
    {
        if (t_value == null)
        {
            t_value = obj;
            t_owner = owner;
            t_generation = generation;
            return true;
        }
        return false;
    }
}
