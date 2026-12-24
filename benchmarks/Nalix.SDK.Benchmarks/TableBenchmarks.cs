// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Benchmarks;

/// <summary>The pending-request table and the event dispatcher of one session, without a socket.</summary>
internal static class TableBenchmarks
{
    private static readonly int[] s_inFlight = [1, 16, 256, 4096];

    /// <summary>
    /// One reply with N requests of its opcode in the table. The request it is for rejects it by predicate, so the
    /// table stays as it is: the walk, one request asked and one deserialization.
    /// </summary>
    internal static void Dispatch()
    {
        foreach (int threads in new[] { 1, 4 })
        {
            foreach (int count in s_inFlight)
            {
                using TcpSession session = new(new TransportOptions());
                List<PendingRequest<Control>> pending = Fill(session, count);

                Measure.Row($"dispatch in-flight={count}", threads, _ =>
                {
                    BufferLease frame = Reply((ushort)((count / 2) + 1));
                    return () => session.DispatchPendingMessage(frame);
                });

                pending.ForEach(static p => p.Return(wasAwaited: false));
            }
        }
    }

    /// <summary>One reply that every request of its opcode has to be asked about: they all wait by predicate.</summary>
    internal static void Predicate()
    {
        foreach (int threads in new[] { 1, 4 })
        {
            foreach (int count in new[] { 1, 4, 16 })
            {
                using TcpSession session = new(new TransportOptions());
                List<PendingRequest<Control>> pending = Fill(session, count, numbered: false);

                Measure.Row($"dispatch by-predicate in-flight={count}", threads, _ =>
                {
                    BufferLease frame = Reply(1);
                    return () => session.DispatchPendingMessage(frame);
                });

                pending.ForEach(static p => p.Return(wasAwaited: false));
            }
        }
    }

    /// <summary>A whole request in the table: rent, subscribe, the reply, the result, return; with N-1 others waiting.</summary>
    internal static void Cycle()
    {
        foreach (int threads in new[] { 1, 4 })
        {
            foreach (int count in s_inFlight)
            {
                using TcpSession session = new(new TransportOptions());
                List<PendingRequest<Control>> pending = Fill(session, count - 1);

                Measure.Row($"cycle in-flight={count}", threads, thread =>
                {
                    ushort sequence = (ushort)(60_000 + thread);
                    BufferLease frame = Reply(sequence);
                    Func<Control, bool> accept = static _ => true;
                    return () =>
                    {
                        PendingRequest<Control> request = PendingRequest<Control>.Rent(session, accept, sequence);
                        request.Subscribe();
                        ValueTask<Control> task = request.WaitAsync(30_000, CancellationToken.None);
                        session.DispatchPendingMessage(frame);
                        while (!task.IsCompleted)
                        {
                            Thread.SpinWait(1);
                        }

                        task.GetAwaiter().GetResult().Dispose();
                        request.Return(wasAwaited: true);
                    };
                });

                pending.ForEach(static p => p.Return(wasAwaited: false));
            }
        }
    }

    /// <summary>What the dispatcher does with every received frame.</summary>
    internal static void Events()
    {
        foreach (int threads in new[] { 1, 4 })
        {
            using TcpSession session = new(new TransportOptions());
            SessionEventDispatcher events = new(session);
            Func<ReadOnlyMemory<byte>, Task> completed = static _ => Task.CompletedTask;
            EventHandler<IBufferLease> received = static (_, _) => { };

            Measure.Row("frame, no subscribers", threads, _ =>
            {
                BufferLease frame = Reply(1);
                return () =>
                {
                    events.RaiseWithLease(null, frame);
                    events.RunAsyncHandlers(null, frame, null);
                };
            });

            Measure.Row("frame, OnMessageReceived", threads, _ =>
            {
                BufferLease frame = Reply(1);
                return () => events.RaiseWithLease(received, frame);
            });

            Measure.Row("frame, OnMessageAsync x1", threads, _ =>
            {
                BufferLease frame = Reply(1);
                return () => events.RunAsyncHandlers(completed, frame, null);
            });

            Func<ReadOnlyMemory<byte>, Task> three = completed + completed + completed;
            Measure.Row("frame, OnMessageAsync x3", threads, _ =>
            {
                BufferLease frame = Reply(1);
                return () => events.RunAsyncHandlers(three, frame, null);
            });

            Posted("posted frame, OnMessageReceived", threads, (events, frame) => events.RaiseWithLease(received, frame));
            Posted("posted frame, OnMessageAsync x1", threads, (events, frame) => events.RunAsyncHandlers(completed, frame, null));
        }
    }

    /// <summary>The same with a dispatcher, which runs the work after the call that posted it, as a game loop does.</summary>
    private static void Posted(string name, int threads, Action<SessionEventDispatcher, BufferLease> raise)
        => Measure.Row(name, threads, _ =>
        {
            KeepingDispatcher dispatcher = new();
            TcpSession session = new(new TransportOptions { Dispatcher = dispatcher });
            SessionEventDispatcher events = new(session);
            BufferLease frame = Reply(1);
            return () =>
            {
                raise(events, frame);
                dispatcher.Run();
            };
        });

    private static List<PendingRequest<Control>> Fill(TransportSession session, int count, bool numbered = true)
    {
        List<PendingRequest<Control>> pending = new(count);
        for (int i = 0; i < count; i++)
        {
            PendingRequest<Control> request = PendingRequest<Control>.Rent(session, static _ => false, numbered ? (ushort)(i + 1) : (ushort)0);
            request.Subscribe();
            pending.Add(request);
        }

        return pending;
    }

    private static BufferLease Reply(ushort sequence)
    {
        using Control packet = new();
        byte[] frame = packet.Serialize();
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan((int)PacketHeaderOffset.SequenceId), sequence);
        return BufferLease.CopyFrom(frame);
    }

    private sealed class KeepingDispatcher : IThreadDispatcher
    {
        private Action? _work;

        public void Post(Action action) => _work = action;

        public void Run() => _work!();
    }
}
