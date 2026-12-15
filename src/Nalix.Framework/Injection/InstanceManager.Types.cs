// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;

namespace Nalix.Framework.Injection;

public sealed partial class InstanceManager
{
    #region Struct Keys

    /// <summary>
    /// Lightweight hashable key for constructor signature.
    /// </summary>
    private readonly struct ActivatorKey : IEquatable<ActivatorKey>
    {
        public readonly int Arity;
        public readonly RuntimeTypeHandle P0;
        public readonly RuntimeTypeHandle P1;
        public readonly RuntimeTypeHandle P2;
        public readonly RuntimeTypeHandle P3;
        public readonly RuntimeTypeHandle P4;
        public readonly RuntimeTypeHandle Target;

        // Types of the arguments after the fifth; null when there are five or fewer.
        private readonly RuntimeTypeHandle[]? _rest;

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public ActivatorKey(Type t, object?[]? args)
        {
            Target = t.TypeHandle;
            Arity = args?.Length ?? 0;

            P0 = default; P1 = default; P2 = default; P3 = default; P4 = default;
            _rest = null;
            if (Arity > 0)
            {
                P0 = (args![0]?.GetType() ?? typeof(object)).TypeHandle;
            }

            if (Arity > 1)
            {
                P1 = (args![1]?.GetType() ?? typeof(object)).TypeHandle;
            }

            if (Arity > 2)
            {
                P2 = (args![2]?.GetType() ?? typeof(object)).TypeHandle;
            }

            if (Arity > 3)
            {
                P3 = (args![3]?.GetType() ?? typeof(object)).TypeHandle;
            }

            if (Arity > 4)
            {
                P4 = (args![4]?.GetType() ?? typeof(object)).TypeHandle;
            }

            if (Arity > 5)
            {
                _rest = new RuntimeTypeHandle[Arity - 5];
                for (int i = 0; i < _rest.Length; i++)
                {
                    _rest[i] = (args![i + 5]?.GetType() ?? typeof(object)).TypeHandle;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ActivatorKey other)
            => Target.Equals(other.Target)
               && P0.Equals(other.P0)
               && P1.Equals(other.P1)
               && P2.Equals(other.P2)
               && P3.Equals(other.P3)
               && P4.Equals(other.P4)
               && Arity == other.Arity
               && REST_EQUALS(_rest, other._rest);

        private static bool REST_EQUALS(RuntimeTypeHandle[]? a, RuntimeTypeHandle[]? b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }

            if (a is null || b is null || a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj)
            => obj is ActivatorKey k && this.Equals(k);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            HashCode hc = new();
            hc.Add(Target);
            hc.Add(Arity);
            hc.Add(P0);
            hc.Add(P1);
            hc.Add(P2);
            hc.Add(P3);
            hc.Add(P4);
            if (_rest is not null)
            {
                foreach (RuntimeTypeHandle handle in _rest)
                {
                    hc.Add(handle);
                }
            }

            return hc.ToHashCode();
        }
    }

    #endregion Struct Keys
}

