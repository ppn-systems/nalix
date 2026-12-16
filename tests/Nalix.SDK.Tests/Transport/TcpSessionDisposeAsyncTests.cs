// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Codec.DataFrames;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

/// <summary>
/// <see cref="TransportSession.DisposeAsync"/> completes only after the receive loop has stopped, so no background work
/// of the session runs once the call returns. <see cref="TransportSession.Dispose()"/> only starts the shutdown.
/// </summary>
[Collection(TestCollections.RealServer)]
public sealed class TcpSessionDisposeAsyncTests : IDisposable
{
    public TcpSessionDisposeAsyncTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        TestEnvironment.SetupCertificate();
    }

    public void Dispose() => Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);

    [Fact]
    public async Task DisposeAsync_WhenConnected_ReturnsAfterTheReceiveLoopHasStopped()
    {
        int port = TestEnvironment.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();

        try
        {
            TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
            await session.ConnectAsync();

            Task receiveLoop = (Task)typeof(TcpSession)
                .GetField("_loopTask", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session)!;
            Assert.False(receiveLoop.IsCompleted);

            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(receiveLoop.IsCompleted, "DisposeAsync must not return while the receive loop is still running");
            Assert.False(session.IsConnected);
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    [Fact]
    public async Task Dispose_WhenDisconnectWaitsBehindDisposeAsync_LetsDisconnectFinish()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        (TcpSession session, Socket serverSide, ManualResetEventSlim releaseHandler, Task disposeAsync) =
            await StartDisposeAsyncHoldingTheLockAsync(listener, testCt);
        using Socket server = serverSide;
        using ManualResetEventSlim release = releaseHandler;

        Task disconnect = session.DisconnectAsync();
        Assert.False(disconnect.IsCompleted);

        session.Dispose();
        release.Set();

        await disposeAsync.WaitAsync(TimeSpan.FromSeconds(10), testCt);
        await disconnect.WaitAsync(TimeSpan.FromSeconds(10), testCt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_WhenConnectWaitsBehindDisposeAsync_FailsTheWaitingConnect(bool withProxyHeader)
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        (TcpSession session, Socket serverSide, ManualResetEventSlim releaseHandler, Task disposeAsync) =
            await StartDisposeAsyncHoldingTheLockAsync(listener, testCt);
        using Socket server = serverSide;
        using ManualResetEventSlim release = releaseHandler;

        Task connect = withProxyHeader
            ? session.ConnectWithProxyAsync([0x0D, 0x0A], ct: testCt)
            : session.ConnectAsync(ct: testCt);
        Assert.False(connect.IsCompleted);

        session.Dispose();
        release.Set();

        await disposeAsync.WaitAsync(TimeSpan.FromSeconds(10), testCt);

        // Disposed while it waited for the lock: it must not open a socket on the disposed session.
        _ = await Assert.ThrowsAsync<ObjectDisposedException>(() => connect.WaitAsync(TimeSpan.FromSeconds(10), testCt));
    }

    /// <summary>
    /// Connects, blocks the receive loop in OnMessageReceived, and starts
    /// DisposeAsync, which then holds the connection lock until the loop stops.
    /// </summary>
    private static async Task<(TcpSession Session, Socket ServerSide, ManualResetEventSlim ReleaseHandler, Task DisposeAsync)>
        StartDisposeAsyncHoldingTheLockAsync(TcpListener listener, CancellationToken testCt)
    {
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port, AutoReconnectEnabled = false });
        Task<Socket> acceptTask = listener.AcceptSocketAsync(testCt).AsTask();
        await session.ConnectAsync(ct: testCt);
        Socket serverSide = await acceptTask.WaitAsync(TimeSpan.FromSeconds(10), testCt);

        ManualResetEventSlim releaseHandler = new(initialState: false);
        TaskCompletionSource handlerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnMessageReceived += (_, _) =>
        {
            _ = handlerEntered.TrySetResult();
            _ = releaseHandler.Wait(TimeSpan.FromSeconds(30));
        };

        // A plain header-only frame: the receive loop delivers it to OnMessageReceived and stays in the handler.
        byte[] frame = new byte[2 + 6];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), (ushort)frame.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), 0xFFFF);
        _ = await serverSide.SendAsync(frame, SocketFlags.None, testCt);
        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), testCt);

        Task disposeAsync = session.DisposeAsync().AsTask();
        return (session, serverSide, releaseHandler, disposeAsync);
    }
}
