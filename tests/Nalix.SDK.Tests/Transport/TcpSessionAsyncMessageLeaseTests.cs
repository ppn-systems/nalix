// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

/// <summary>
/// The buffer handed to <c>OnMessageAsync</c> must stay alive until every subscribed handler has finished, and a
/// dispatcher that refuses the work item must not leak it.
/// </summary>
public sealed class TcpSessionAsyncMessageLeaseTests
{
    [Fact]
    public async Task OnMessageAsync_WhenAnotherHandlerCompletesFirst_KeepsTheBufferForTheSlowHandler()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = port, AutoReconnectEnabled = false });

        IBufferLease? captured = null;
        int generationAtDispatch = -1;
        client.OnMessageReceived += (_, lease) =>
        {
            captured = lease;
            generationAtDispatch = lease.Generation;
        };

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<int> slowSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageAsync += async memory =>
        {
            await gate.Task.ConfigureAwait(false);
            _ = slowSaw.TrySetResult(captured!.Generation);
        };
        client.OnMessageAsync += _ => Task.CompletedTask;

        Task<Socket> accept = listener.AcceptSocketAsync();
        await client.ConnectAsync(ct: TestContext.Current.CancellationToken);
        using Socket server = await accept.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        _ = await server.SendAsync(Frame(), SocketFlags.None, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => captured is not null);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        gate.SetResult();

        // The slow handler still holds the same, unreleased lease.
        Assert.Equal(generationAtDispatch, await slowSaw.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OnMessageAsync_WhenDispatcherRefusesTheWorkItem_ReleasesTheBuffer()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        RefuseOnceDispatcher dispatcher = new();
        using TcpSession client = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = port,
            AutoReconnectEnabled = false,
            Dispatcher = dispatcher,
        });

        IBufferLease? captured = null;
        int generationAtDispatch = -1;
        TaskCompletionSource errored = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageReceived += (_, lease) =>
        {
            captured = lease;
            generationAtDispatch = lease.Generation;

            // The next work item is the OnMessageAsync dispatch for this same frame.
            dispatcher.RefuseNext();
        };
        client.OnMessageAsync += _ => Task.CompletedTask;
        client.OnError += (_, _) => errored.TrySetResult();

        Task<Socket> accept = listener.AcceptSocketAsync();
        await client.ConnectAsync(ct: TestContext.Current.CancellationToken);
        using Socket server = await accept.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        _ = await server.SendAsync(Frame(), SocketFlags.None, TestContext.Current.CancellationToken);
        await errored.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => captured is not null && captured.Generation != generationAtDispatch);

        // The lease went back to the pool: its generation moved on.
        Assert.NotEqual(generationAtDispatch, captured!.Generation);
    }

    private static byte[] Frame()
    {
        byte[] payload = new byte[32];
        for (int i = 12; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        byte[] frame = new byte[TcpSession.HeaderSize + payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        payload.CopyTo(frame, TcpSession.HeaderSize);
        return frame;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    /// <summary>Runs work items inline, but refuses the one that follows a call to <see cref="RefuseNext"/>.</summary>
    private sealed class RefuseOnceDispatcher : IThreadDispatcher
    {
        private int _refuse;

        public void RefuseNext() => Volatile.Write(ref _refuse, 1);

        public void Post(Action action)
        {
            if (Interlocked.Exchange(ref _refuse, 0) == 1)
            {
                throw new InvalidOperationException("dispatcher is shutting down");
            }

            action();
        }
    }
}
