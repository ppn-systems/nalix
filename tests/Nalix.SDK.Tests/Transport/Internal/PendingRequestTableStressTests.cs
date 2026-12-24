// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.IO;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Internal;

[Collection(TestCollections.RealServer)]
public sealed class PendingRequestTableStressTests
{
    private const int Workers = 24;
    private const int RequestsPerWorker = 150;
    private const int LongTimeoutMs = 60_000;

    public PendingRequestTableStressTests() => PacketRegistry.Build();

    [Fact]
    public async Task RequestAsync_WithRandomRepliesRejectionsAndDisconnects_EndsEveryRequestOnceWithItsOwnOutcome()
    {
        using DirectDispatchSession session = new();
        ConcurrentQueue<Sent> wire = new();
        ConcurrentDictionary<ushort, byte> rejected = new();
        session.Sent = packet => wire.Enqueue(new Sent(
            packet.Header.SequenceId, ((TimeSync)packet).Timestamp, ((TimeSync)packet).MonoTicks < LongTimeoutMs));

        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(2));
        Task server = Task.Run(() => Serve(session, wire, rejected, stop.Token));
        int disconnects = 0;
        Task dropper = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(7).ConfigureAwait(false);
                _ = Interlocked.Increment(ref disconnects);
                session.DispatchPendingDisconnect(new IOException("dropped"));
            }
        });

        int[] outcomes = await Task.WhenAll(Enumerable.Range(0, Workers).Select(worker => Task.Run(async () =>
        {
            Random random = new(worker);
            int ended = 0;
            for (int i = 0; i < RequestsPerWorker; i++)
            {
                await OneRequestAsync(session, random, (worker * RequestsPerWorker) + i, rejected).ConfigureAwait(false);
                ended++;
            }

            return ended;
        })));

        await stop.CancelAsync();
        await server;
        await dropper;

        Assert.Equal(Workers * RequestsPerWorker, outcomes.Sum());
        Assert.True(disconnects > 0);
        Assert.Equal(0, PendingRequestTableTests.Count(session.PendingRequests));
    }

    private static async Task OneRequestAsync(
        DirectDispatchSession session, Random random, int id, ConcurrentDictionary<ushort, byte> rejected)
    {
        bool byPredicate = random.Next(3) == 0;
        bool sharedNumber = !byPredicate && random.Next(3) == 0;
        bool failOnDirective = random.Next(2) == 0;
        int timeoutMs = random.Next(8) == 0 ? random.Next(1, 15) : LongTimeoutMs;

        using TimeSync request = new();
        request.Initialize(ControlType.PING, sharedNumber ? (ushort)(60_000 + random.Next(4)) : (ushort)0);
        request.Timestamp = id;
        request.MonoTicks = timeoutMs; // tells the server whether it may stay silent

        using CancellationTokenSource cts = new();
        if (random.Next(10) == 0)
        {
            cts.CancelAfter(random.Next(0, 5));
        }

        RequestOptions options = RequestOptions.Default.WithTimeout(timeoutMs).WithRetry(0);
        options = failOnDirective ? options with { FailOnDirective = true } : options;

        try
        {
            using TimeSync reply = await session.RequestAsync<TimeSync>(
                request, options, byPredicate ? r => r.Timestamp == id : null, cts.Token).ConfigureAwait(false);

            if (byPredicate)
            {
                Assert.Equal(id, reply.Timestamp);
            }
            else
            {
                Assert.Equal(request.Header.SequenceId, reply.Header.SequenceId);
            }
        }
        catch (RequestRejectedException ex)
        {
            Assert.True(failOnDirective);
            Assert.Equal(request.Header.SequenceId, ex.SequenceId);
            Assert.True(rejected.ContainsKey(ex.SequenceId));
        }
        catch (TimeoutException)
        {
            Assert.NotEqual(LongTimeoutMs, timeoutMs);
        }
        catch (OperationCanceledException)
        {
            Assert.True(cts.IsCancellationRequested);
        }
        catch (NetworkException ex)
        {
            Assert.IsType<IOException>(ex.InnerException);
        }
    }

    // The receive loop: answers what was sent in random order, with FAIL directives and foreign frames in between.
    private static void Serve(
        DirectDispatchSession session, ConcurrentQueue<Sent> wire, ConcurrentDictionary<ushort, byte> rejected, CancellationToken ct)
    {
        Random random = new(12_345);
        List<Sent> open = [];
        while (!ct.IsCancellationRequested)
        {
            while (wire.TryDequeue(out Sent sent))
            {
                open.Add(sent);
            }

            if (open.Count == 0)
            {
                Thread.Yield();
                continue;
            }

            int index = random.Next(open.Count);
            Sent next = open[index];
            int choice = random.Next(10);
            if (choice == 0)
            {
                rejected[next.SequenceId] = 0;
                using Directive fail = new();
                fail.Initialize(ControlType.FAIL, ProtocolReason.RATE_LIMITED, ProtocolAdvice.RETRY,
                    next.SequenceId, arg0: TimeSync.StaticOpCode);
                Deliver(session, fail.Serialize());
                continue; // a request that did not opt in still waits for its reply
            }

            if (choice == 1)
            {
                using Control foreign = new();
                foreign.Initialize(ControlType.PONG, next.SequenceId);
                Deliver(session, foreign.Serialize());
                continue;
            }

            open.RemoveAt(index);
            if (choice == 2 && next.MayStaySilent)
            {
                continue;
            }

            using TimeSync reply = new();
            reply.Initialize(ControlType.PONG, next.SequenceId);
            reply.Timestamp = next.Id;
            Deliver(session, reply.Serialize());
        }
    }

    private static void Deliver(DirectDispatchSession session, byte[] frame)
    {
        using BufferLease lease = BufferLease.CopyFrom(frame);
        session.DispatchPendingMessage(lease);
    }

    private readonly record struct Sent(ushort SequenceId, long Id, bool MayStaySilent);
}
