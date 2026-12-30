// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;

namespace Nalix.Database.Queries;

internal static class QueryPredicateHelper
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AppendRowPredicate<TRow>(
        ref RowPredicate<TRow>? slot0,
        ref RowPredicate<TRow>? slot1,
        RowPredicate<TRow> next)
        where TRow : struct
    {
        if (slot0 is null)
        {
            slot0 = next;
            return;
        }

        if (slot1 is null)
        {
            slot1 = next;
            return;
        }

        RowPredicate<TRow> existing = slot1;
        slot1 = (in r) => existing(in r) && next(in r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AppendStatefulPredicate<TRow, TState>(
        ref StatefulRowPredicate<TRow, TState>? slot1,
        StatefulRowPredicate<TRow, TState> next)
        where TRow : struct
    {
        if (slot1 is null)
        {
            slot1 = next;
            return;
        }

        StatefulRowPredicate<TRow, TState> existing = slot1;
        slot1 = (in row, state) => existing(in row, state) && next(in row, state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Matches<TRow>(
        in TRow candidate,
        RowPredicate<TRow>? p0,
        RowPredicate<TRow>? p1)
        where TRow : struct
        => (p0 is null || p0(in candidate)) &&
           (p1 is null || p1(in candidate));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Matches<TRow, TState>(
        in TRow candidate,
        TState state,
        RowPredicate<TRow>? p0,
        RowPredicate<TRow>? p1,
        StatefulRowPredicate<TRow, TState>? sp0,
        StatefulRowPredicate<TRow, TState>? sp1)
        where TRow : struct
        => (p0 is null || p0(in candidate)) &&
           (p1 is null || p1(in candidate)) &&
           (sp0 is null || sp0(in candidate, state)) &&
           (sp1 is null || sp1(in candidate, state));
}
