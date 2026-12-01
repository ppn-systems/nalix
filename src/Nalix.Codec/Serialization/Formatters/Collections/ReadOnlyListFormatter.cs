// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Extensions;
using Nalix.Codec.Serialization.Internal;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Serialization.Formatters.Collections;

/// <summary>
/// Provides serialization and deserialization for <see cref="IReadOnlyList{T}"/>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
[System.Diagnostics.StackTraceHidden]
[System.Diagnostics.DebuggerStepThrough]
[SkipLocalsInit]
[System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class ReadOnlyListFormatter<
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties |
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicProperties)] T> : IFormatter<IReadOnlyList<T>>
{
    private static IFormatter<T>? s_elementFormatter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IFormatter<T> GetElementFormatter()
        => s_elementFormatter ??= FormatterProvider.Get<T>();

    private static string DebuggerDisplay => $"ReadOnlyListFormatter<{typeof(T).FullName}>";

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Serialize(ref DataWriter writer, in IReadOnlyList<T> value)
    {
        if (value is null)
        {
            writer.Write(SerializerBounds.Null);
            return;
        }

        int count = value.Count;
        writer.Write(count);
        if (count == 0)
        {
            return;
        }

        IFormatter<T> elem = GetElementFormatter();
        for (int i = 0; i < count; i++)
        {
            elem.Serialize(ref writer, value[i]);
        }
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IReadOnlyList<T> Deserialize(ref DataReader reader)
    {
        if (!FormatterProvider.EnterReadDepth(ref reader))
        {
            return default!;
        }

        try
        {
            int length = reader.ReadInt32();
            if (length == SerializerBounds.Null)
            {
                return null!;
            }

            if (length == 0)
            {
                return Array.Empty<T>();
            }

            if (!CollectionGuard.TryEnsureRead<T>(ref reader, length))
            {
                return default!;
            }

            T[] array = new T[length];
            IFormatter<T> elem = GetElementFormatter();
            for (int i = 0; i < length; i++)
            {
                if (reader.IsFailed)
                {
                    return null!;
                }

                array[i] = elem.Deserialize(ref reader);
                if (reader.IsFailed)
                {
                    return null!;
                }
            }

            return array;
        }
        finally
        {
            FormatterProvider.ExitReadDepth();
        }
    }
}
