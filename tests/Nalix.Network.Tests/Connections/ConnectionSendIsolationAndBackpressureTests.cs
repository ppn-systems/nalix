// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Xunit;

namespace Nalix.Network.Tests.Connections;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionSendIsolationAndBackpressureTests : IDisposable
{
    private readonly List<IDisposable> _resources = [];

    public void Dispose()
    {
        foreach (IDisposable resource in _resources)
        {
            try { resource.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    [Fact]
    public async Task Send_SyncWhileSendLockIsHeld_BlocksUntilSendLockIsReleased()
    {
        (Connection connection, Socket client) = CreateConnectionPair();
        IAsyncDisposable lockScope = await connection.Transport.AcquireSendLockAsync();

        byte[] payload = [1, 2, 3, 4];
        Task syncSendTask = Task.Run(() => connection.Transport.Send(payload));

        await Task.Delay(100);
        syncSendTask.IsCompleted.Should().BeFalse("sync Send must share the same send lock as AcquireSendLockAsync/SendAsync");
        client.Available.Should().Be(0, "no frame bytes should be written to the wire while another caller holds the send lock");

        await lockScope.DisposeAsync();
        await syncSendTask.WaitAsync(TimeSpan.FromSeconds(5));

        byte[] recv = new byte[16];
        int read = await client.ReceiveAsync(recv).WaitAsync(TimeSpan.FromSeconds(5));
        read.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task SendAsync_WhenPendingSendsExceedsMax_ThrowsNetworkException()
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;
        options.MaxPendingSends = 1;
        options.SendTimeoutMs = 5_000;

        try
        {
            (Connection connection, _) = CreateConnectionPair();
            IAsyncDisposable lockScope = await connection.Transport.AcquireSendLockAsync();

            byte[] payload = [5, 6, 7, 8];
            Task firstPending = connection.Transport.SendAsync(payload).AsTask();
            await Task.Delay(50);

            firstPending.IsCompleted.Should().BeFalse(
                $"firstPending must remain blocked on SendLock while MaxPendingSends={options.MaxPendingSends} (status={firstPending.Status}, ex={firstPending.Exception})");

            Func<Task> second = () => connection.Transport.SendAsync(payload).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            _ = await second.Should().ThrowAsync<NetworkException>(
                "a second queued send past MaxPendingSends=1 must fail fast with backpressure");

            await lockScope.DisposeAsync();
            await firstPending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task SendAsync_WhenWaitingPastSendTimeoutMs_ThrowsTimeoutException()
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;
        options.MaxPendingSends = 1024;
        options.SendTimeoutMs = 80;

        try
        {
            (Connection connection, _) = CreateConnectionPair();
            IAsyncDisposable lockScope = await connection.Transport.AcquireSendLockAsync();

            try
            {
                byte[] payload = [9, 10, 11, 12];
                Func<Task> act = () => connection.Transport.SendAsync(payload).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                FluentAssertions.Specialized.ExceptionAssertions<TimeoutException> ex = await act.Should().ThrowAsync<TimeoutException>(
                    "SendAsync must not wait indefinitely when the send lock is held beyond SendTimeoutMs");
                ex.Which.Message.Should().Contain("TCP send");
            }
            finally
            {
                await lockScope.DisposeAsync();
            }
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task Send_SyncWhenWaitingPastSendTimeoutMs_ThrowsTimeoutException()
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;
        options.MaxPendingSends = 1024;
        options.SendTimeoutMs = 80;

        try
        {
            (Connection connection, _) = CreateConnectionPair();
            IAsyncDisposable lockScope = await connection.Transport.AcquireSendLockAsync();

            try
            {
                byte[] payload = [13, 14, 15, 16];
                Action act = () => connection.Transport.Send(payload);
                Func<Task> sendTask = () => Task.Run(act).WaitAsync(TimeSpan.FromSeconds(2));
                FluentAssertions.Specialized.ExceptionAssertions<TimeoutException> ex = await sendTask.Should().ThrowAsync<TimeoutException>(
                    "sync Send must fail with TimeoutException when the send lock is held beyond SendTimeoutMs");
                ex.Which.Message.Should().Contain("TCP send");
            }
            finally
            {
                await lockScope.DisposeAsync();
            }
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task Send_SyncWhenPendingSendsExceedsMax_ThrowsNetworkException()
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;
        options.MaxPendingSends = 1;
        options.SendTimeoutMs = 5_000;

        try
        {
            (Connection connection, _) = CreateConnectionPair();
            IAsyncDisposable lockScope = await connection.Transport.AcquireSendLockAsync();

            byte[] payload = [17, 18, 19, 20];
            Task firstPending = connection.Transport.SendAsync(payload).AsTask();
            await Task.Delay(50);

            Action syncSend = () => connection.Transport.Send(payload);
            _ = syncSend.Should().Throw<NetworkException>(
                "sync Send must enforce MaxPendingSends backpressure");

            await lockScope.DisposeAsync();
            await firstPending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task Send_WithZeroTimeoutAndCancelableToken_CoversContendedAndLinkedPaths()
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;

        try
        {
            // 1. SendTimeoutMs = 0 (infinite wait path for sync Send, fast SendAsync, and contended SendAsync)
            options.MaxPendingSends = 1024;
            options.SendTimeoutMs = 0;

            (Connection conn0, Socket client0) = CreateConnectionPair();
            byte[] payload = [21, 22, 23, 24];

            conn0.Transport.Send(payload);
            await conn0.Transport.SendAsync(payload);

            IAsyncDisposable scope0 = await conn0.Transport.AcquireSendLockAsync();
            Task queued0 = conn0.Transport.SendAsync(payload).AsTask();
            await Task.Delay(30);
            await scope0.DisposeAsync();
            await queued0.WaitAsync(TimeSpan.FromSeconds(5));

            byte[] recv = new byte[64];
            int totalRead = 0;
            while (totalRead < 18)
            {
                totalRead += await client0.ReceiveAsync(recv.AsMemory(totalRead)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            totalRead.Should().Be(18);

            // 2. SendTimeoutMs > 0 with uncancelable (pooled TryReset reuse) & cancelable linked CTS
            options.SendTimeoutMs = 5_000;
            (Connection conn1, Socket client1) = CreateConnectionPair();

            await conn1.Transport.SendAsync(payload);
            await conn1.Transport.SendAsync(payload);

            using CancellationTokenSource ctsOk = new();
            await conn1.Transport.SendAsync(payload, ctsOk.Token);

            IAsyncDisposable scope1 = await conn1.Transport.AcquireSendLockAsync();
            try
            {
                using CancellationTokenSource ctsCancel = new(40);
                Func<Task> canceled = () => conn1.Transport.SendAsync(payload, ctsCancel.Token).AsTask();
                _ = await canceled.Should().ThrowAsync<OperationCanceledException>();
            }
            finally
            {
                await scope1.DisposeAsync();
            }

            client1.Available.Should().Be(18);
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Theory]
    [InlineData(30_000)] // one frame
    [InlineData(60_000)] // fragmented
    public async Task SendAsync_WhenSocketWriteBlocksPastSendTimeoutMs_ThrowsTimeoutException(int payloadSize)
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalTimeout = options.SendTimeoutMs;
        options.SendTimeoutMs = 300;
        try
        {
            // The client never reads, so the server's socket write blocks once the small buffers fill up.
            (Connection connection, _) = CreateConnectionPair(smallBuffers: true);
            byte[] payload = new byte[payloadSize];

            Func<Task> fill = async () =>
            {
                for (int i = 0; i < 2_000; i++)
                {
                    await connection.Transport.SendAsync(payload).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                }
            };

            _ = await fill.Should().ThrowExactlyAsync<TimeoutException>();
        }
        finally
        {
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Theory]
    [InlineData(30_000)] // one frame
    [InlineData(60_000)] // fragmented
    public async Task SendAsync_WhenCallerCancelsBlockedSocketWrite_ThrowsOperationCanceledException(int payloadSize)
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalTimeout = options.SendTimeoutMs;
        options.SendTimeoutMs = 0;
        try
        {
            (Connection connection, _) = CreateConnectionPair(smallBuffers: true);
            byte[] payload = new byte[payloadSize];
            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(500));

            Func<Task> fill = async () =>
            {
                for (int i = 0; i < 2_000; i++)
                {
                    await connection.Transport.SendAsync(payload, cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                }
            };

            _ = await fill.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            options.SendTimeoutMs = originalTimeout;
        }
    }

    private (Connection Connection, Socket Client) CreateConnectionPair(bool smallBuffers = false)
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(listener);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(client);
        if (smallBuffers)
        {
            client.ReceiveBufferSize = 4096;
        }

        client.Connect((IPEndPoint)listener.LocalEndPoint!);

        Socket server = listener.Accept();
        _resources.Add(server);
        if (smallBuffers)
        {
            server.SendBufferSize = 4096;
        }

        Connection connection = new(server, new StubOpCodeExtractor());
        _resources.Add(connection);
        return (connection, client);
    }

    private sealed class StubOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
