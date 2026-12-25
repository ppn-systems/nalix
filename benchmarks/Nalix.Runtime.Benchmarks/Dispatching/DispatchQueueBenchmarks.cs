// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Codec.DataFrames;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Routing;
using Nalix.Runtime.Routing;

namespace Nalix.Runtime.Benchmarks.Dispatching;

/// <summary>
/// Push, claim, dequeue and release on <see cref="DispatchChannel{TPacket}"/> alone. Every connection always has
/// <see cref="InFlight"/> packets queued: the thread that claimed it pushes as many again after the release. The
/// reported time is the wall time per packet across all threads. The cleanup also prints how many claims failed
/// although a connection was ready.
/// </summary>
[MemoryDiagnoser]
[GcServer(true)]
[SimpleJob(warmupCount: 4, iterationCount: 8)]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class DispatchChannelBenchmarks
{
    private const int Operations = 1 << 18;
    private const int Connections = 256;

    private readonly Dictionary<IConnection, QueueLease> _leases = [];
    private DispatchChannel<IPacket> _channel = null!;
    private WorkerThreads _threads = null!;
    private long _claims;
    private long _missed;

    public static IEnumerable<int> WorkerCounts => new[] { 1, 2, 4, System.Environment.ProcessorCount }.Distinct();

    [ParamsSource(nameof(WorkerCounts))]
    public int Workers { get; set; }

    [Params(1, 16)]
    public int InFlight { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        DispatchQueueSetup.ConfigurePool();
        _channel = new DispatchChannel<IPacket>();

        for (int i = 0; i < Connections; i++)
        {
            QueueConnection connection = new();
            QueueLease lease = new();
            _leases.Add(connection, lease);
            for (int j = 0; j < this.InFlight; j++)
            {
                _channel.Push(connection, lease);
            }
        }

        _threads = new WorkerThreads(this.Workers, this.Work);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        Console.WriteLine(
            $"// Workers={this.Workers} InFlight={this.InFlight} Claims={_claims} FailedWhileReady={_missed} " +
            $"Share={(double)_missed / Math.Max(1, _claims + _missed):P4}");
        _threads.Dispose();
        _channel.Dispose();
    }

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Queue() => _threads.Run();

    private void Work(int index)
    {
        int quota = Operations / this.Workers;
        long claims = 0;
        long missed = 0;

        for (int done = 0; done < quota;)
        {
            if (!_channel.TryClaim(out IDispatchSession? session))
            {
                if (_channel.HasClaimableConnection)
                {
                    missed++;
                }

                Thread.SpinWait(1);
                continue;
            }

            claims++;
            IConnection connection = session.Connection;
            int count = 0;
            while (session.TryDequeue(out IBufferLease? lease))
            {
                lease.Dispose();
                count++;
            }

            session.Dispose();

            QueueLease next = _leases[connection];
            for (int i = 0; i < count; i++)
            {
                _channel.Push(connection, next);
            }

            done += count;
        }

        _ = Interlocked.Add(ref _claims, claims);
        _ = Interlocked.Add(ref _missed, missed);
    }
}

/// <summary>
/// The whole way through <see cref="PacketDispatchChannel"/>: one receiving thread, the dispatch workers and a
/// handler that does nothing. A connection gets its next <see cref="InFlight"/> packets when all of the previous
/// ones are released. The reported time is the wall time per packet.
/// </summary>
[MemoryDiagnoser]
[GcServer(true)]
[SimpleJob(warmupCount: 4, iterationCount: 8)]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class DispatchWorkerBenchmarks
{
    private const int Operations = 1 << 18;
    private const int Connections = 1024;

    private readonly QueueConnection[] _connections = new QueueConnection[Connections];
    private readonly QueueLease[] _leases = new QueueLease[Connections];
    private readonly int[] _sent = new int[Connections];
    private PacketDispatchChannel _dispatch = null!;

    public static IEnumerable<int> WorkerCounts => DispatchChannelBenchmarks.WorkerCounts;

    [ParamsSource(nameof(WorkerCounts))]
    public int Workers { get; set; }

    [Params(1, 16)]
    public int InFlight { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        DispatchQueueSetup.ConfigurePool();
        _dispatch = DispatchQueueSetup.Start(this.Workers);

        for (int i = 0; i < Connections; i++)
        {
            _connections[i] = new QueueConnection();
            _leases[i] = new QueueLease();
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _dispatch.Dispose();

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Dispatch()
    {
        int left = Operations;
        for (int i = 0; left > 0; i = (i + 1) % Connections)
        {
            QueueLease lease = _leases[i];
            if (lease.Released != _sent[i])
            {
                continue;
            }

            int count = Math.Min(this.InFlight, left);
            _sent[i] += count;
            left -= count;
            for (int j = 0; j < count; j++)
            {
                _dispatch.HandlePacket(lease, _connections[i]);
            }
        }

        for (int i = 0; i < Connections; i++)
        {
            while (_leases[i].Released != _sent[i])
            {
                Thread.SpinWait(1);
            }
        }
    }
}

/// <summary>
/// One packet at a time to dispatch workers that have nothing else to do: the next one is sent as soon as the
/// previous one is released, so it meets a worker on its way to sleep or already parked. The reported time is the
/// round trip from the receiving thread to the release of the packet.
/// </summary>
[MemoryDiagnoser]
[GcServer(true)]
[SimpleJob(warmupCount: 4, iterationCount: 8)]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed in GlobalCleanup.")]
public class DispatchWakeBenchmarks
{
    private const int Operations = 1 << 14;

    private readonly QueueConnection _connection = new();
    private readonly QueueLease _lease = new();
    private PacketDispatchChannel _dispatch = null!;
    private int _sent;

    [ParamsSource(typeof(DispatchChannelBenchmarks), nameof(DispatchChannelBenchmarks.WorkerCounts))]
    public int Workers { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        DispatchQueueSetup.ConfigurePool();
        _dispatch = DispatchQueueSetup.Start(this.Workers);
    }

    [GlobalCleanup]
    public void Cleanup() => _dispatch.Dispose();

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Wake()
    {
        for (int i = 0; i < Operations; i++)
        {
            _sent++;
            _dispatch.HandlePacket(_lease, _connection);
            while (_lease.Released != _sent)
            {
                Thread.SpinWait(1);
            }
        }
    }
}

internal static class DispatchQueueSetup
{
    private const ushort OpCode = 1;

    public static void ConfigurePool()
    {
        try
        {
            ObjectPoolManager.Configure(new ObjectPoolManager());
        }
        catch (InvalidOperationException)
        {
            // Already configured.
        }
    }

    public static PacketDispatchChannel Start(int workers)
    {
        PacketDispatchChannel channel = new(options =>
        {
            options.Drain.Count = workers;
            ((IPacketHandlerBuilder<IPacket>)options).RegisterHandler(
                OpCode,
                new PacketMetadata(new PacketOpcodeAttribute(OpCode), null, new PacketPermissionAttribute(PermissionLevel.NONE), null, null),
                "Noop",
                instance: null,
                typeof(void),
                expectedPacketType: typeof(MemoryPacket),
                static (_, _) => default);
        });
        channel.Activate();
        return channel;
    }
}

/// <summary>A lease that stands for every packet of one connection and counts how often it was released.</summary>
internal sealed class QueueLease : IBufferLease
{
    private readonly byte[] _buffer = CreatePacket();
    private int _released;

    /// <summary>Releases of one connection come from one worker at a time, so a plain count is enough.</summary>
    public int Released => Volatile.Read(ref _released);

    public int Length => _buffer.Length;

    public bool EncryptedOnWire { get; set; }

    public int Capacity => _buffer.Length;

    public Span<byte> Span => _buffer;

    public Span<byte> SpanFull => _buffer;

    public ReadOnlyMemory<byte> Memory => _buffer;

    public void Dispose() => Volatile.Write(ref _released, _released + 1);

    public void Retain() { }

    public void CommitLength(int length) { }

    public bool ReleaseOwnership(out byte[]? buffer, out int start, out int length)
    {
        buffer = null;
        start = 0;
        length = 0;
        return false;
    }

    private static byte[] CreatePacket()
    {
        byte[] buffer = new byte[PacketHeader.Size];
        PacketHeader header = default;
        header.OpCode = 1;
        header.Priority = PacketPriority.NONE;
        MemoryMarshal.Write(buffer, in header);
        return buffer;
    }
}

internal sealed class QueueConnection : IConnection, IConnection.ITransport, IOpCodeExtractor
{
    public bool IsDisposed => false;
    public ulong ConnectionId => 0;
    public string? UserId { get; set; }
    public long UpTime => 0;
    public long LastPingTime => 0;
    public INetworkEndpoint NetworkEndpoint => null!;
    public IObjectMap<AttributeKey, object> Attributes => null!;
    public bool ExcludeFromIdleTimeout { get; set; }
    public IOpCodeExtractor PacketClassifier => this;
    public ConcurrentDictionary<ushort, object> RateLimitCache => null!;
    public Bytes32 Secret { get; set; }
    public PermissionLevel Level { get; set; }
    public CipherSuiteType Algorithm { get; set; }
    public IConnection.ITransport Transport => this;
    public int ErrorCount => 0;

    public TransportFraming Framing => TransportFraming.UInt16LengthPrefixed;
    public ISequenceCounter SendSequence => null!;
    public ISequenceCounter ReceiveSequence => null!;

#pragma warning disable CS0067
    public event EventHandler<IConnectionEventArgs>? ConnectionClosed;
    public event EventHandler<IConnectionEventArgs>? MessageProcessing;
    public event EventHandler<IConnectionEventArgs>? MessageProcessed;
#pragma warning restore CS0067

    public ushort Extract(ReadOnlySpan<byte> payload) => 1;
    public void UpdateIdleTimeout(int newTimeoutMs) { }
    public void Disconnect(string? reason = null) { }
    public void IncrementErrorCount() { }
    public void Dispose() { }

    public uint NextSendSequence() => 0;
    public uint NextReceiveSequence() => 0;
    public uint CurrentSendSequence => 0;
    public uint CurrentReceiveSequence => 0;
    public void Send(ReadOnlySpan<byte> message) { }
    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => default;
    public ValueTask<IAsyncDisposable> AcquireSendLockAsync(CancellationToken cancellationToken = default) => default;
    public void BeginReceive(CancellationToken cancellationToken = default) { }
    public void UseFraming(TransportFraming framing) { }
}
