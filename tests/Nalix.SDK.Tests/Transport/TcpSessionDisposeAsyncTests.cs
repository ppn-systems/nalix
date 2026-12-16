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
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port, AutoReconnectEnabled = false });
        Task<Socket> acceptTask = listener.AcceptSocketAsync(testCt).AsTask();
        await session.ConnectAsync(ct: testCt);
        using Socket serverSide = await acceptTask.WaitAsync(TimeSpan.FromSeconds(10), testCt);

        using ManualResetEventSlim releaseHandler = new(initialState: false);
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

        // DisposeAsync holds the connection lock until the receive loop stops; the disconnect queues behind it.
        Task disposeAsync = session.DisposeAsync().AsTask();
        Task disconnect = session.DisconnectAsync();
        Assert.False(disconnect.IsCompleted);

        session.Dispose();
        releaseHandler.Set();

        await disposeAsync.WaitAsync(TimeSpan.FromSeconds(10), testCt);
        await disconnect.WaitAsync(TimeSpan.FromSeconds(10), testCt);
    }
}
