// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Extensions;
using Nalix.Codec.Serialization.Internal;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Serialization.Formatters.Collections;

/// <summary>
/// Provides serialization and deserialization for <see cref="ImmutableArray{T}"/>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
[System.Diagnostics.StackTraceHidden]
[System.Diagnostics.DebuggerStepThrough]
[SkipLocalsInit]
[System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class ImmutableArrayFormatter<
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicProperties)] T> : IFormatter<ImmutableArray<T>>
{
    private static IFormatter<T>? s_elementFormatter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IFormatter<T> GetElementFormatter()
        => s_elementFormatter ??= FormatterProvider.Get<T>();

    private static string DebuggerDisplay => $"ImmutableArrayFormatter<{typeof(T).FullName}>";

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Serialize(ref DataWriter writer, in ImmutableArray<T> value)
    {
        if (value.IsDefault)
        {
            writer.Write(SerializerBounds.Null);
            return;
        }

        int count = value.Length;
        writer.Write(count);
        if (count == 0)
        {
            return;
        }

        IFormatter<T> elem = GetElementFormatter();
        ReadOnlySpan<T> span = value.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            elem.Serialize(ref writer, span[i]);
        }
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ImmutableArray<T> Deserialize(ref DataReader reader)
    {
        if (!FormatterProvider.EnterReadDepth(ref reader))
        {
            return default;
        }

        try
        {
            int length = reader.ReadInt32();
            if (length == SerializerBounds.Null)
            {
                return default;
            }

            if (length == 0)
            {
                return ImmutableArray<T>.Empty;
            }

            if (!CollectionGuard.TryEnsureRead<T>(ref reader, length))
            {
                return default;
            }

            T[] array = new T[length];
            IFormatter<T> elem = GetElementFormatter();
            for (int i = 0; i < length; i++)
            {
                if (reader.IsFailed)
                {
                    return default;
                }

                array[i] = elem.Deserialize(ref reader);
                if (reader.IsFailed)
                {
                    return default;
                }
            }

            return ImmutableCollectionsMarshal.AsImmutableArray(array);
        }
        finally
        {
            FormatterProvider.ExitReadDepth();
        }
    }
}
