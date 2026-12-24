// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Abstractions.Networking;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The turn to read the history: one question at a time in the process, waited for without holding a thread.
/// </summary>
/// <remarks>
/// A connection has at most one question at the process gate. Its other questions wait for that one, in the order
/// they came, so the question of another connection waits behind at most one question of each connection. At most
/// <see cref="MaxWaitingPerConnection"/> questions of a connection wait; a further one is refused.
/// </remarks>
internal static class HistoryTurn
{
    /// <summary>The most questions of one connection that wait, besides the one that has or is waiting for the gate.</summary>
    public const int MaxWaitingPerConnection = 32;

    private static readonly SemaphoreSlim s_gate = new(1, 1);

    // Keyed by the connection object, so nothing has to be cleaned up when a connection ends.
    private static readonly ConditionalWeakTable<IConnection, Line> s_lines = [];

    /// <summary>
    /// Puts a question of <paramref name="connection"/> in line, before returning, and completes when it has the turn;
    /// disposing the result passes the turn on. <see langword="null"/> when too many of its questions wait already.
    /// </summary>
    /// <remarks>A cancelled wait throws <see cref="OperationCanceledException"/> and leaves nothing taken.</remarks>
    public static Task<Holder>? TryTake(IConnection connection, CancellationToken cancellationToken)
    {
        Line line = s_lines.GetValue(connection, static _ => new Line());
        if (Interlocked.Increment(ref line.Questions) > MaxWaitingPerConnection + 1)
        {
            _ = Interlocked.Decrement(ref line.Questions);
            return null;
        }

        return WAIT(line, cancellationToken);
    }

    // Runs on the caller up to the first wait that does not complete at once, which keeps the order of arrival.
    private static async Task<Holder> WAIT(Line line, CancellationToken cancellationToken)
    {
        bool first = false;
        try
        {
            await line.First.WaitAsync(cancellationToken).ConfigureAwait(false);
            first = true;
            await s_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Holder(line);
        }
        catch
        {
            LEAVE(line, first);
            throw;
        }
    }

    // Gives up the place of one question; `first` says whether it was the connection's one at the process gate.
    private static void LEAVE(Line line, bool first)
    {
        if (first)
        {
            _ = line.First.Release();
        }

        _ = Interlocked.Decrement(ref line.Questions);
    }

    /// <summary>The turn while it is held.</summary>
    public readonly struct Holder : IDisposable
    {
        private readonly Line _line;

        internal Holder(Line line) => _line = line;

        public void Dispose()
        {
            _ = s_gate.Release();
            LEAVE(_line, first: true);
        }
    }

    /// <summary>The questions of one connection.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1001:Types that own disposable fields should be disposable",
        Justification = "The semaphore never creates a wait handle, so there is nothing to release; the line goes with its connection.")]
    internal sealed class Line
    {
        // Held by the one question of the connection that has, or is waiting for, the process gate.
        public readonly SemaphoreSlim First = new(1, 1);

        // Questions of the connection that are in line or have the turn.
        public int Questions;
    }
}
