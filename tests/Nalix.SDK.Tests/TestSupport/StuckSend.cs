// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Nalix.SDK.Tests.TestSupport;

/// <summary>
/// Brings a sender whose peer does not read to a known state: one write stays pending, and frames are held behind it.
/// </summary>
internal static class StuckSend
{
    // Decides only how many rounds there are: a round is accepted by what the sends behind the pending one do.
    private static readonly TimeSpan s_quiet = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Works in rounds: sends until a send stays pending, then adds sends behind it until <paramref name="enough"/>
    /// says so. A send accepted at once behind it shows that the pending one is the write itself. If the pending send
    /// ends meanwhile, or one behind it is not accepted at once, nothing was stuck: <paramref name="drain"/> lets the
    /// peer read what was sent, and the next round begins.
    /// </summary>
    /// <param name="send">Makes the next send.</param>
    /// <param name="enough">Given the number of sends accepted behind the pending one, whether that is enough.</param>
    /// <param name="drain">Completes when the peer has read enough for every send made to end.</param>
    /// <param name="ct">The token of the test; nothing else ends the rounds.</param>
    /// <returns>Every send made, and the pending one.</returns>
    public static async Task<(List<TSend> Sends, TSend Pending)> FillAsync<TSend>(
        Func<TSend> send, Func<int, bool> enough, Func<List<TSend>, Task> drain, CancellationToken ct)
        where TSend : Task
    {
        List<TSend> sends = [];

        TSend Next()
        {
            ct.ThrowIfCancellationRequested();
            TSend next = send();
            sends.Add(next);
            return next;
        }

        while (true)
        {
            TSend pending = Next();
            if (!pending.IsCompleted)
            {
                _ = await Task.WhenAny(pending, Task.Delay(s_quiet, ct));
            }

            if (pending.IsCompleted)
            {
                await pending;
                continue;
            }

            for (int accepted = 1; Next().IsCompletedSuccessfully && !pending.IsCompleted; accepted++)
            {
                if (enough(accepted))
                {
                    return (sends, pending);
                }
            }

            await drain(sends);
        }
    }
}
