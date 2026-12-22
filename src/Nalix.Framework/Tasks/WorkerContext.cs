// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Identity;

namespace Nalix.Framework.Tasks;

/// <summary>
/// The view of a running worker that is handed to its work delegate.
/// </summary>
[SkipLocalsInit]
internal sealed class WorkerContext(
    WorkerState st,
    CancellationToken token) : IWorkerContext
{
    private readonly WorkerState _st = st;

    // The token the work runs with: the worker's own, or the one linked to its execution timeout.
    private readonly CancellationToken _token = token;

    public ISnowflake Id => _st.Id;
    public string Name => _st.Name;
    public string Group => _st.Group;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Beat() => _st.Beat();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Advance(long delta, string? note = null) => _st.Add(delta, note);

    public bool IsCancellationRequested => _token.IsCancellationRequested;
}
