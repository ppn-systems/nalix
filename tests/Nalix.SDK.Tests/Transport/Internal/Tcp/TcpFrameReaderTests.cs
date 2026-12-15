// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net.Sockets;
using System.Net;
using System.Reflection;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Codec.Transforms;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;
using Nalix.Environment.Sequencing;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Transport.Internal.Tcp;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport.Internal.Tcp;

[Collection(TestCollections.RealServer)]
public sealed class TcpFrameReaderTests
{
    [Fact]
    public void ProcessNormalFrame_WhenSequenceIsRejected_DoesNotUpdateSequenceCounter()
    {
        // TcpFrameReader caches its SequenceOptions instance in a static readonly field the first time the type is
        // used. Mutating a fresh ConfigurationManager.Get<SequenceOptions>() result would miss that instance whenever
        // the configuration was reloaded after the reader type was initialized, so change the exact object the reader
        // reads and restore it afterwards.
        FieldInfo optionsField = typeof(TcpFrameReader).GetField("s_sequenceOptions", BindingFlags.Static | BindingFlags.NonPublic)!;
        Nalix.Environment.Options.SequenceOptions seqOpts = (Nalix.Environment.Options.SequenceOptions)optionsField.GetValue(null)!;
        uint prevTcpWindow = seqOpts.TcpWindow;
        seqOpts.TcpWindow = 0;
        try
        {
            TransportOptions options = new() { Algorithm = CipherSuiteType.Chacha20Poly1305 };
            using TcpSession session = new(options);
            int delivered = 0;
            session.OnMessageReceived += (_, _) =>
            {
                delivered++;
            };

            Span<byte> secretBytes = stackalloc byte[32];
            secretBytes.Fill(0x33);
            session.State.Secret = new Bytes32(secretBytes);
            session.State.EncryptionEnabled = true;

            object reader = typeof(TcpSession).GetField("_reader", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
            MethodInfo processNormal = reader.GetType().GetMethod("PROCESS_NORMAL_FRAME", BindingFlags.Instance | BindingFlags.NonPublic)!;
            SequenceCounter recvSeq = (SequenceCounter)reader.GetType().GetProperty("Sequence", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(reader)!;

            byte[] validPlain = new byte[PacketHeader.Size + 4];

            using (BufferLease plain10 = BufferLease.CopyFrom(validPlain))
            {
                IBufferLease enc10 = FrameCipher.EncryptFrame(plain10.AsRef(), session.State.Secret.AsSpan(), seq: 10u, CipherSuiteType.Chacha20Poly1305);
                processNormal.Invoke(reader, [enc10]);
            }

            Assert.Equal(1, delivered);
            Assert.Equal(10u, recvSeq.Current());

            // Now send seq = 8. Since TcpWindow == 0 (strict ordering), IsValid(8, 0) returns false.
            // The rejected packet must NOT call UpdateTo(8) in the finally block!
            using (BufferLease plain8 = BufferLease.CopyFrom(validPlain))
            {
                IBufferLease enc8 = FrameCipher.EncryptFrame(plain8.AsRef(), session.State.Secret.AsSpan(), seq: 8u, CipherSuiteType.Chacha20Poly1305);
                processNormal.Invoke(reader, [enc8]);
            }

            Assert.Equal(1, delivered);
            Assert.True(recvSeq.IsValid(8u, window: 32), "Rejected packet must not mark bit in SequenceCounter via finally block.");
        }
        finally
        {
            seqOpts.TcpWindow = prevTcpWindow;
        }
    }

    [Fact]
    public async Task ReceiveLoopAsync_FrameLargerThanBufferSize_IsDeliveredWithoutError()
    {
        // BufferSize is documented as the socket buffer size and allows values down to 2048, while the server sends
        // unfragmented frames of up to MaxChunkSize (32,000) bytes. A frame larger than BufferSize is still a valid
        // frame and must be delivered, not treated as a protocol violation.
        TransportOptions options = new() { BufferSize = 4096 };
        using TcpSession session = new(options);
        Exception? fatalError = null;
        int deliveredLength = -1;
        TaskCompletionSource<bool> deliveredTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accept = listener.AcceptSocketAsync();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        using Socket server = await accept.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        using TcpFrameReader reader = new(
            () => client,
            options,
            session.State,
            lease =>
            {
                // The lease is borrowed: the reader releases it after this callback returns.
                deliveredLength = lease.Length;
                _ = deliveredTcs.TrySetResult(true);
            },
            (ex, failedSocket) =>
            {
                fatalError = ex;
                _ = deliveredTcs.TrySetResult(false);
            });

        byte[] payload = new byte[10_000];
        byte[] framed = new byte[TcpSession.HeaderSize + payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)framed.Length);
        payload.CopyTo(framed.AsSpan(TcpSession.HeaderSize));

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task loop = reader.ReceiveLoopAsync(cts.Token);

        _ = await server.SendAsync(framed, SocketFlags.None, TestContext.Current.CancellationToken);
        bool delivered = await deliveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Null(fatalError);
        Assert.True(delivered);
        Assert.Equal(payload.Length, deliveredLength);
    }

    [Fact]
    public async Task ReceiveLoopAsync_AfterCompletedLoop_CanStillReassembleFragments()
    {
        TransportOptions options = new();
        using TcpSession session = new(options);
        int delivered = 0;
        Exception? fatalError = null;
        TaskCompletionSource<bool> deliveredTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnMessageReceived += (_, _) => _ = Interlocked.Increment(ref delivered);

        using TcpListener listener1 = new(IPAddress.Loopback, 0);
        listener1.Start();
        int port1 = ((IPEndPoint)listener1.LocalEndpoint).Port;

        using Socket client1 = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accept1 = listener1.AcceptSocketAsync();
        await client1.ConnectAsync(IPAddress.Loopback, port1, TestContext.Current.CancellationToken);
        using Socket server1 = await accept1.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        server1.Shutdown(SocketShutdown.Both);

        Socket currentSocket = client1;
        using TcpFrameReader reader = new(
            () => currentSocket,
            options,
            session.State,
            lease =>
            {
                try
                {
                    _ = Interlocked.Increment(ref delivered);
                    _ = deliveredTcs.TrySetResult(true);
                }
                finally
                {
                    lease.Dispose();
                }
            },
            (ex, _) => fatalError = ex);

        await reader.ReceiveLoopAsync(TestContext.Current.CancellationToken);
        fatalError = null;

        // Second loop reusing the same TcpFrameReader instance with a fragmented payload.
        using TcpListener listener2 = new(IPAddress.Loopback, 0);
        listener2.Start();
        int port2 = ((IPEndPoint)listener2.LocalEndpoint).Port;

        using Socket client2 = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accept2 = listener2.AcceptSocketAsync();
        await client2.ConnectAsync(IPAddress.Loopback, port2, TestContext.Current.CancellationToken);
        using Socket server2 = await accept2.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        currentSocket = client2;

        byte[] chunkBody = new byte[12];
        chunkBody.AsSpan().Fill(0x42);
        chunkBody.AsSpan(0, PacketConstants.HeaderSize).Clear();
        byte[] fragPayload = new byte[Nalix.Environment.Fragments.FragmentHeader.WireSize + chunkBody.Length];
        new Nalix.Environment.Fragments.FragmentHeader(streamId: 77, chunkIndex: 0, totalChunks: 1, isLast: true).WriteTo(fragPayload);
        chunkBody.CopyTo(fragPayload.AsSpan(Nalix.Environment.Fragments.FragmentHeader.WireSize));

        byte[] framed = new byte[TcpSession.HeaderSize + fragPayload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)framed.Length);
        fragPayload.CopyTo(framed.AsSpan(TcpSession.HeaderSize));

        using CancellationTokenSource cts2 = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task loop2 = reader.ReceiveLoopAsync(cts2.Token);

        _ = await server2.SendAsync(framed, SocketFlags.None, TestContext.Current.CancellationToken);
        _ = await deliveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cts2.CancelAsync();
        await loop2.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Null(fatalError);
        Assert.Equal(1, Volatile.Read(ref delivered));
    }
}
