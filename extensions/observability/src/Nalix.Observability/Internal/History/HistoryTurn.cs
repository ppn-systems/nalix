// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The process-wide turn to read the history: one question at a time, waited for without holding a thread.
/// </summary>
internal static class HistoryTurn
{
    private static readonly SemaphoreSlim s_gate = new(1, 1);

    /// <summary>Waits for the turn; disposing the result passes it on.</summary>
    /// <exception cref="OperationCanceledException">The wait was cancelled; the turn was not taken.</exception>
    public static async ValueTask<Holder> TakeAsync(CancellationToken cancellationToken)
    {
        await s_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return default;
    }

    /// <summary>The turn while it is held.</summary>
    public readonly struct Holder : IDisposable
    {
        public void Dispose() => _ = s_gate.Release();
    }
}
