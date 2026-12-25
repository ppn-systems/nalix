// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Environment.Fragments;
using Nalix.Framework.Memory.Objects;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Internal.Transport;
using Xunit;
using NetworkDiagnostics = Nalix.Network.DiagnosticsEvents;

namespace Nalix.Integration.Tests.Tcp;

/// <summary>
/// While the receive loop of a TCP connection runs, its buffer, its receive context and its fragment assembler are its
/// own. A connection closed meanwhile gives them and its pooled instance back once, when the loop has ended.
/// </summary>
[Collection(TestCollections.BufferPool)]
public sealed class TcpReceiveStateReleaseTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private static readonly IOpCodeExtractor s_extractor = new OpCodeExtractor();

    private readonly List<IDisposable> _resources = [];
    private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly PoisonBufferPool _pool;
    private readonly long _instancesOut;
    private readonly long _contextsOut;

    public TcpReceiveStateReleaseTests()
    {
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _listener.Listen(64);

        // The first connection of a process prepares pooled instances; do it before the pool is in place.
        (Socket client, Socket server) = this.CreatePair();
        new Connection(server, s_extractor).Dispose();
        client.Dispose();

        _instancesOut = Outstanding<SocketConnection>();
        _contextsOut = Outstanding<PooledSocketReceiveContext>();
        _pool = PoisonBufferPool.Install();
    }

    public void Dispose()
    {
        SocketConnection.s_afterShutdownHook = null;
        foreach (IDisposable resource in _resources)
        {
            resource.Dispose();
        }

        _listener.Dispose();
        _pool.Dispose();
    }

    [Theory]
    [InlineData(TransportFraming.UInt16LengthPrefixed, false)]
    [InlineData(TransportFraming.UInt16LengthPrefixed, true)]
    [InlineData(TransportFraming.VarIntLengthPrefixed, false)]
    public async Task Dispose_WhenAnotherThreadHoldsTheProcessor_ReleasesAfterTheLoopHasEnded(TransportFraming framing, bool openStream)
    {
        (Socket client, Connection connection) = this.Connect();
        using HeldProcessor processor = new();
        connection.MessageProcessing += processor.ProcessFrame;
        connection.Transport.UseFraming(framing);
        SocketConnection instance = SocketOf(connection);
        int generation = instance.Generation;
        connection.Transport.BeginReceive();
        Task loop = instance.ReceiveLoopTask!;

        byte[] frame = FrameBytes.Frame(FrameBytes.Payload(32), framing);
        byte[] first = openStream ? FrameBytes.Chunk(7, 0, 2, FrameBytes.Payload(100)) : [];
        _ = await client.SendAsync((byte[])[.. first, .. frame, .. frame], SocketFlags.None);
        Assert.True(processor.Entered.Wait(s_timeout));
        object? buffer = Read(instance, "_buffer");

        await Task.Run(connection.Dispose).WaitAsync(s_timeout);

        // The loop is still working with all of it, and the instance is not in its pool.
        Assert.Same(buffer, Read(instance, "_buffer"));
        Assert.Equal(openStream ? 1 : null, ((FragmentAssembler?)Read(instance, "_fragmentAssembler"))?.OpenStreamCount);
        Assert.NotNull(Read(instance, "_recvCtx"));
        Assert.Equal(generation, instance.Generation);

        int rented = _pool.Rented;
        processor.Release.Set();
        await loop.WaitAsync(s_timeout);

        // No further frame is handed to a closed connection, not even copied out of the buffer for it.
        Assert.Equal(1, processor.Calls);
        Assert.Equal(rented, _pool.Rented);
        Assert.Null(Read(instance, "_buffer"));
        Assert.Null(Read(instance, "_recvCtx"));
        Assert.Null(Read(instance, "_fragmentAssembler"));
        Assert.Equal(generation + 1, instance.Generation);
        await this.AssertAllReturnedAsync();
    }

    [Fact]
    public async Task Dispose_WhenManyConnectionsAreReceiving_ReturnsEverythingOnceAndWritesNothingAfter()
    {
        const int Total = 1024;
        const int AtOnce = 16;
        ConcurrentQueue<string> closeErrors = new();
        ConcurrentQueue<Exception> loopFailures = new();
        using IDisposable listener = NetworkDiagnostics.Source.Subscribe(new CloseErrorObserver(closeErrors));
        CountingProcessor processor = new();
        byte[] uint16Traffic = BuildTraffic(TransportFraming.UInt16LengthPrefixed);
        byte[] varIntTraffic = BuildTraffic(TransportFraming.VarIntLengthPrefixed);

        for (int done = 0; done < Total; done += AtOnce)
        {
            List<Task> round = [];
            for (int i = 0; i < AtOnce; i++)
            {
                TransportFraming framing = i % 4 == 0 ? TransportFraming.VarIntLengthPrefixed : TransportFraming.UInt16LengthPrefixed;
                (Socket client, Socket server) = this.CreatePair();
                Connection connection = new(server, s_extractor) { Level = PermissionLevel.ESTABLISHED };
                connection.MessageProcessing += processor.ProcessFrame;
                connection.Transport.UseFraming(framing);
                connection.Transport.BeginReceive();
                round.Add(SendAndCloseAsync(
                    client, connection, framing == TransportFraming.VarIntLengthPrefixed ? varIntTraffic : uint16Traffic, loopFailures));
            }

            await Task.WhenAll(round).WaitAsync(s_timeout);
        }

        // The connections must have been receiving when they were closed.
        Assert.True(processor.Calls > Total, $"calls={processor.Calls}");
        await this.AssertAllReturnedAsync(loopFailures.Count, closeErrors.Count);
    }

    [Fact]
    public async Task ReceiveLoop_WhenThePeerCloses_ReturnsEverythingOnce()
    {
        (Socket client, Connection connection) = this.Connect();
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int closes = 0;
        connection.ConnectionClosed += (_, _) =>
        {
            _ = Interlocked.Increment(ref closes);
            closed.TrySetResult();
        };
        connection.Transport.BeginReceive();
        Task loop = SocketOf(connection).ReceiveLoopTask!;

        client.Dispose();
        await loop.WaitAsync(s_timeout);
        await closed.Task.WaitAsync(s_timeout);
        connection.Dispose();

        Assert.Equal(1, closes);
        await this.AssertAllReturnedAsync();
    }

    [Fact]
    public async Task ReceiveLoop_WhenItsProcessorClosesTheConnection_ReturnsEverythingOnce()
    {
        (Socket client, Connection connection) = this.Connect();
        CountingProcessor processor = new(static args => args.Connection.Disconnect());
        connection.MessageProcessing += processor.ProcessFrame;
        int closes = 0;
        connection.ConnectionClosed += (_, _) => Interlocked.Increment(ref closes);
        connection.Transport.BeginReceive();
        Task loop = SocketOf(connection).ReceiveLoopTask!;

        byte[] frame = FrameBytes.Frame(FrameBytes.Payload(32));
        _ = await client.SendAsync((byte[])[.. frame, .. frame], SocketFlags.None);
        await loop.WaitAsync(s_timeout);

        Assert.Equal(1, processor.Calls);
        Assert.Equal(1, closes);
        await this.AssertAllReturnedAsync();
    }

    [Fact]
    public async Task BeginReceive_WhenTheConnectionIsAlreadyClosed_StartsNoLoop()
    {
        (Socket _, Connection connection) = this.Connect();
        Task? loop = null;

        // Inside DISPOSE, after the instance is marked as disposed and before it can reach its pool.
        SocketConnection.s_afterShutdownHook = instance =>
        {
            instance.BeginReceive();
            loop = instance.ReceiveLoopTask;
        };
        connection.Dispose();

        Assert.Null(loop);
        await this.AssertAllReturnedAsync();
    }

    [Fact]
    public async Task Dispose_WhenReceivingNeverStarted_ReturnsEverythingOnce()
    {
        (Socket _, Connection connection) = this.Connect();

        connection.Dispose();
        connection.Dispose();

        await this.AssertAllReturnedAsync();
    }

    [Fact]
    public async Task Dispose_WhileBeginReceiveIsStillRunning_ReleasesAfterItHasReturned()
    {
        (Socket _, Connection connection) = this.Connect();
        using HeldProcessor processor = new();
        connection.MessageProcessing += processor.ProcessFrame;
        SocketConnection instance = SocketOf(connection);
        int generation = instance.Generation;

        // Bytes that are there already are handled by BeginReceive on the thread of its caller.
        connection.InjectPreReadBytes(FrameBytes.Frame(FrameBytes.Payload(32)));
        Task starting = Task.Run(() => connection.Transport.BeginReceive());
        Assert.True(processor.Entered.Wait(s_timeout));
        connection.Dispose();

        Assert.Equal(generation, instance.Generation);
        Assert.NotNull(Read(instance, "_buffer"));

        processor.Release.Set();
        await starting.WaitAsync(s_timeout);

        Assert.True(SpinWait.SpinUntil(() => instance.Generation != generation, s_timeout));
        // In its pool without the task of its old loop.
        Assert.Null(instance.ReceiveLoopTask);
        await this.AssertAllReturnedAsync();
    }

    [Fact]
    public async Task Dispose_WhenTheSocketWasDetached_ReturnsEverythingOnceWhenTheReceiveEnds()
    {
        (Socket client, Connection connection) = this.Connect();
        connection.Transport.BeginReceive();
        SocketConnection instance = SocketOf(connection);
        Task loop = instance.ReceiveLoopTask!;
        int generation = instance.Generation;
        using Socket detached = instance.Unwrap();

        connection.Dispose();

        // A receive is still posted on the detached socket.
        Assert.Equal(generation, instance.Generation);
        Assert.NotNull(Read(instance, "_buffer"));

        _ = client.Send(new byte[] { 1, 2, 3 });
        await loop.WaitAsync(s_timeout);

        Assert.Equal(generation + 1, instance.Generation);
        await this.AssertAllReturnedAsync();
    }

    [Fact]
    public async Task ReceiveLoop_WhenItsListenerStops_ReturnsEverythingOnce()
    {
        (Socket _, Connection connection) = this.Connect();
        using CancellationTokenSource listenerStopped = new();
        connection.Transport.BeginReceive(listenerStopped.Token);
        Task loop = SocketOf(connection).ReceiveLoopTask!;

        await listenerStopped.CancelAsync();
        await loop.WaitAsync(s_timeout);
        connection.Dispose();

        await this.AssertAllReturnedAsync();
    }

    private static async Task SendAndCloseAsync(Socket client, Connection connection, byte[] traffic, ConcurrentQueue<Exception> loopFailures)
    {
        Task loop = SocketOf(connection).ReceiveLoopTask!;
        Task sending = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    _ = await client.SendAsync(traffic, SocketFlags.None);
                }
            }
            catch (SocketException)
            {
                // The connection was closed.
            }
            catch (ObjectDisposedException)
            {
                // The test closed the client.
            }
        });

        await Task.Delay(Random.Shared.Next(0, 12));
        await Task.Run(connection.Dispose);
        try
        {
            await loop.WaitAsync(s_timeout);
        }
        catch (Exception ex)
        {
            loopFailures.Enqueue(ex);
        }

        client.Dispose();
        await sending.WaitAsync(s_timeout);
    }

    /// <summary>
    /// Small and large frames, so the buffer keeps growing and shrinking, and with a fixed prefix fragment streams
    /// that are open while other frames arrive.
    /// </summary>
    private static byte[] BuildTraffic(TransportFraming framing)
    {
        List<byte> traffic = [];
        bool fragments = framing == TransportFraming.UInt16LengthPrefixed;
        for (int round = 0; round < 8; round++)
        {
            ushort stream = (ushort)(1 + round);
            if (fragments)
            {
                traffic.AddRange(FrameBytes.Chunk(stream, 0, 3, FrameBytes.Payload(3000)));
            }

            traffic.AddRange(FrameBytes.Frame(FrameBytes.Payload(32), framing));
            traffic.AddRange(FrameBytes.Frame(FrameBytes.Payload(20_000), framing));
            if (fragments)
            {
                traffic.AddRange(FrameBytes.Chunk(stream, 1, 3, new byte[6000]));
                traffic.AddRange(FrameBytes.Chunk(stream, 2, 3, new byte[6000]));
            }

            traffic.AddRange(FrameBytes.Frame(FrameBytes.Payload(9000), framing));
            traffic.AddRange(FrameBytes.Frame(FrameBytes.Payload(64), framing));
        }

        return [.. traffic];
    }

    private async Task AssertAllReturnedAsync(int loopFailures = 0, int closeErrors = 0)
    {
        // Frames handed to the thread pool give their leases back when they have run.
        Stopwatch waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(10)
               && (_pool.Outstanding != 0
                   || Outstanding<SocketConnection>() != _instancesOut
                   || Outstanding<PooledSocketReceiveContext>() != _contextsOut))
        {
            await Task.Delay(10);
        }

        // Loops that threw, closes that threw; arrays written after their return, returned twice, not returned.
        Assert.Equal((0, 0, 0, 0, 0), (loopFailures, closeErrors, _pool.WrittenAfterReturn, _pool.ReturnedTwice, _pool.Outstanding));
        Assert.Equal(_instancesOut, Outstanding<SocketConnection>());
        Assert.Equal(_contextsOut, Outstanding<PooledSocketReceiveContext>());
    }

    private (Socket Client, Socket Server) CreatePair()
    {
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(_listener.LocalEndPoint!);
        return (client, _listener.Accept());
    }

    private (Socket Client, Connection Connection) Connect()
    {
        (Socket client, Socket server) = this.CreatePair();
        Connection connection = new(server, s_extractor) { Level = PermissionLevel.ESTABLISHED };
        _resources.Add(client);
        _resources.Add(connection);
        return (client, connection);
    }

    private static long Outstanding<T>() where T : Nalix.Abstractions.IPoolable
        => (long)ObjectPoolManager.Shared.GetTypeInfo<T>()["Outstanding"];

    private static object? Read(SocketConnection instance, string field)
        => typeof(SocketConnection).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static SocketConnection SocketOf(Connection connection)
    {
        object backing = typeof(Connection).GetField("_backing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        return (SocketConnection)backing.GetType().GetField("Socket")!.GetValue(backing)!;
    }

    private sealed class OpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    private sealed class CountingProcessor(Action<IConnectionEventArgs>? onFrame = null) : IFrameProcessor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public bool SupportsInlineProcessing => true;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            _ = Interlocked.Increment(ref _calls);
            onFrame?.Invoke(args);
        }
    }

    /// <summary>Holds the thread of the first frame until the test lets it go.</summary>
    private sealed class HeldProcessor : IFrameProcessor, IDisposable
    {
        private int _calls;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public int Calls => Volatile.Read(ref _calls);

        public bool SupportsInlineProcessing => true;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                this.Entered.Set();
                _ = this.Release.Wait(s_timeout);
            }
        }

        public void Dispose()
        {
            this.Release.Set();
        }
    }

    private sealed class CloseErrorObserver(ConcurrentQueue<string> errors) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog log && log.Message.Contains("component=socket-dispose-error", StringComparison.Ordinal))
            {
                errors.Enqueue(log.ToString());
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
