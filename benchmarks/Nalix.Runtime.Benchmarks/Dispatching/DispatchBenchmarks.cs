// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Benchmarks.Shared;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Routing;

namespace Nalix.Runtime.Benchmarks.Dispatching;

/// <summary>
/// Dispatches a packet to a handler that does nothing, so the figure is the cost of the dispatch path itself. The
/// threads dispatch either the same opcode, the worst case for the per-handler counters, or one opcode each. A
/// suspending handler completes only after the dispatch has returned to the caller, so every frame on the way is
/// allocated as for a handler that really waits. The reported time is the wall time per packet across all threads.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class DispatchBenchmarks
{
    private const int Operations = 1 << 18;
    private const ushort FirstOpCode = 1;

    [ThreadStatic]
    private static Gate? t_gate;

    private PacketDispatchOptions<IPacket> _options = null!;
    private Thread[] _workers = null!;
    private Barrier _start = null!;
    private Barrier _finish = null!;
    private volatile bool _stop;

    public static IEnumerable<int> ThreadCounts => [1, System.Environment.ProcessorCount];

    [ParamsSource(nameof(ThreadCounts))]
    public int Threads { get; set; }

    [Params(0, 1, 3)]
    public int Middleware { get; set; }

    [Params(false, true)]
    public bool Suspends { get; set; }

    [Params(false, true)]
    public bool OpCodePerThread { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        try
        {
            ObjectPoolManager.Configure(new ObjectPoolManager());
        }
        catch (InvalidOperationException)
        {
            // Already configured.
        }

        _options = new PacketDispatchOptions<IPacket>();
        for (ushort opCode = FirstOpCode; opCode < FirstOpCode + System.Environment.ProcessorCount; opCode++)
        {
            ((IPacketHandlerBuilder<IPacket>)_options).RegisterHandler(
                opCode,
                new PacketMetadata(new PacketOpcodeAttribute(opCode), null, new PacketPermissionAttribute(PermissionLevel.NONE), null, null),
                "Noop",
                instance: null,
                typeof(void),
                expectedPacketType: null,
                this.Suspends ? static (_, _) => t_gate!.Wait() : static (_, _) => default);
        }

        for (int i = 0; i < this.Middleware; i++)
        {
            _ = _options.WithMiddleware(new PassMiddleware());
        }

        _stop = false;
        _start = new Barrier(this.Threads + 1);
        _finish = new Barrier(this.Threads + 1);
        _workers = new Thread[this.Threads];
        for (int i = 0; i < _workers.Length; i++)
        {
            ushort opCode = (ushort)(FirstOpCode + (this.OpCodePerThread ? i : 0));
            _workers[i] = new Thread(() => this.Work(opCode)) { IsBackground = true };
            _workers[i].Start();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _start.SignalAndWait();
        foreach (Thread worker in _workers)
        {
            worker.Join();
        }

        _start.Dispose();
        _finish.Dispose();
    }

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Dispatch()
    {
        _start.SignalAndWait();
        _finish.SignalAndWait();
    }

    private void Work(ushort opCode)
    {
        using BenchmarkConnection connection = new();
        BenchmarkPacket packet = new() { Header = new PacketHeader { OpCode = opCode } };
        Gate gate = new();
        t_gate = gate;
        int count = Operations / this.Threads;

        while (true)
        {
            _start.SignalAndWait();
            if (_stop)
            {
                return;
            }

            for (int i = 0; i < count; i++)
            {
                _ = _options.TryResolveHandler(opCode, out PacketHandler<IPacket> handler);
                ValueTask pending = _options.ExecuteResolvedHandlerAsync(in handler, packet, connection, encryptedOnWire: false);
                if (this.Suspends)
                {
                    if (pending.IsCompleted)
                    {
                        throw new InvalidOperationException("The handler was expected to suspend.");
                    }

                    gate.Open();
                }

                if (!pending.IsCompletedSuccessfully)
                {
                    throw new InvalidOperationException("The handler was expected to have completed.");
                }
            }

            _finish.SignalAndWait();
        }
    }

    [MiddlewareOrder(0)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    internal sealed class PassMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) => next(context.CancellationToken);
    }

    /// <summary>A wait that one thread opens after it started it; reused, so that it allocates nothing itself.</summary>
    internal sealed class Gate : IValueTaskSource<object?>
    {
        private ManualResetValueTaskSourceCore<object?> _core;

        public ValueTask<object?> Wait()
        {
            _core.Reset();
            return new ValueTask<object?>(this, _core.Version);
        }

        public void Open() => _core.SetResult(null);

        public object? GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    internal sealed class BenchmarkPacket : IPacket
    {
        public int Length => 0;

        public PacketHeader Header { get; set; }

        public byte[] Serialize() => [];

        public int Serialize(Span<byte> buffer) => 0;
    }

    internal sealed class BenchmarkConnection : IConnection
    {
        public bool IsDisposed => false;
        public ulong ConnectionId => 0;
        public string? UserId { get; set; }
        public long UpTime => 0;
        public long BytesSent => 0;
        public long BytesReceived => 0;
        public long LastPingTime => 0;
        public INetworkEndpoint NetworkEndpoint => null!;
        public IObjectMap<AttributeKey, object> Attributes => null!;
        public bool ExcludeFromIdleTimeout { get; set; }
        public IOpCodeExtractor PacketClassifier => null!;
        public ConcurrentDictionary<ushort, object> RateLimitCache => null!;
        public Bytes32 Secret { get; set; }
        public PermissionLevel Level { get; set; }
        public CipherSuiteType Algorithm { get; set; }
        public IConnection.ITransport Transport => null!;
        public int ErrorCount => 0;

#pragma warning disable CS0067
        public event EventHandler<IConnectionEventArgs>? ConnectionClosed;
        public event EventHandler<IConnectionEventArgs>? MessageProcessing;
        public event EventHandler<IConnectionEventArgs>? MessageProcessed;
#pragma warning restore CS0067

        public void UpdateIdleTimeout(int newTimeoutMs) { }
        public void Disconnect(string? reason = null) { }
        public void IncrementErrorCount() { }
        public void Dispose() { }
    }
}

/// <summary>
/// Suspending handlers that are completed by a thread that did not dispatch them, as with real I/O. A pair is one
/// dispatching and one completing thread, with InFlight packets suspended at once. The figures include the handoff
/// between the two threads, so compare them with each other, not with the other benchmarks.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class CrossThreadDispatchBenchmarks
{
    private const int Operations = 1 << 17;
    private const ushort OpCode = 1;

    [ThreadStatic]
    private static DispatchBenchmarks.Gate? t_gate;

    private PacketDispatchOptions<IPacket> _options = null!;
    private Thread[] _workers = null!;
    private Barrier _start = null!;
    private Barrier _finish = null!;
    private volatile bool _stop;

    [Params(1, 2)]
    public int Pairs { get; set; }

    [Params(1, 3)]
    public int Middleware { get; set; }

    [Params(1, 16)]
    public int InFlight { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        try
        {
            ObjectPoolManager.Configure(new ObjectPoolManager());
        }
        catch (InvalidOperationException)
        {
            // Already configured.
        }

        _options = new PacketDispatchOptions<IPacket>();
        ((IPacketHandlerBuilder<IPacket>)_options).RegisterHandler(
            OpCode,
            new PacketMetadata(new PacketOpcodeAttribute(OpCode), null, new PacketPermissionAttribute(PermissionLevel.NONE), null, null),
            "Noop",
            instance: null,
            typeof(void),
            expectedPacketType: null,
            static (_, _) => t_gate!.Wait());

        for (int i = 0; i < this.Middleware; i++)
        {
            _ = _options.WithMiddleware(new DispatchBenchmarks.PassMiddleware());
        }

        _stop = false;
        _start = new Barrier(this.Pairs + 1);
        _finish = new Barrier(this.Pairs + 1);
        _workers = new Thread[this.Pairs];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(this.Work) { IsBackground = true };
            _workers[i].Start();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _start.SignalAndWait();
        foreach (Thread worker in _workers)
        {
            worker.Join();
        }

        _start.Dispose();
        _finish.Dispose();
    }

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Dispatch()
    {
        _start.SignalAndWait();
        _finish.SignalAndWait();
    }

    private void Work()
    {
        using DispatchBenchmarks.BenchmarkConnection connection = new();
        DispatchBenchmarks.BenchmarkPacket packet = new() { Header = new PacketHeader { OpCode = OpCode } };
        DispatchBenchmarks.Gate[] gates = new DispatchBenchmarks.Gate[this.InFlight];
        ValueTask[] pending = new ValueTask[this.InFlight];
        for (int i = 0; i < gates.Length; i++)
        {
            gates[i] = new DispatchBenchmarks.Gate();
        }

        Handoff handoff = new();
        Thread completer = new(() => Complete(handoff, gates)) { IsBackground = true };
        completer.Start();

        int round = 0;
        while (true)
        {
            _start.SignalAndWait();
            if (_stop)
            {
                Volatile.Write(ref handoff.Stop, true);
                completer.Join();
                return;
            }

            int rounds = Operations / this.Pairs / this.InFlight;
            for (int r = 0; r < rounds; r++)
            {
                for (int i = 0; i < gates.Length; i++)
                {
                    t_gate = gates[i];
                    _ = _options.TryResolveHandler(OpCode, out PacketHandler<IPacket> handler);
                    pending[i] = _options.ExecuteResolvedHandlerAsync(in handler, packet, connection, encryptedOnWire: false);
                }

                Volatile.Write(ref handoff.Go, ++round);
                while (Volatile.Read(ref handoff.Done) != round)
                {
                    Thread.SpinWait(1);
                }

                for (int i = 0; i < pending.Length; i++)
                {
                    if (!pending[i].IsCompletedSuccessfully)
                    {
                        throw new InvalidOperationException("The handler was expected to have completed.");
                    }
                }
            }

            _finish.SignalAndWait();
        }
    }

    private static void Complete(Handoff handoff, DispatchBenchmarks.Gate[] gates)
    {
        int seen = 0;
        while (!Volatile.Read(ref handoff.Stop))
        {
            if (Volatile.Read(ref handoff.Go) == seen)
            {
                Thread.SpinWait(1);
                continue;
            }

            seen++;
            foreach (DispatchBenchmarks.Gate gate in gates)
            {
                gate.Open();
            }

            Volatile.Write(ref handoff.Done, seen);
        }
    }

    private sealed class Handoff
    {
        public int Go;
        public int Done;
        public bool Stop;
    }
}
