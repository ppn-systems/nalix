// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

[Collection(TestCollections.RealServer)]
public sealed class TcpSessionBufferSizeTests
{
    [Fact]
    public async Task ConnectAsync_AppliesTransportBufferSizeToTheSocket()
    {
        const int BufferSize = 4096;
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port, BufferSize = BufferSize });
            Task<Socket> accept = listener.AcceptSocketAsync();
            await client.ConnectAsync();
            using Socket serverSide = await accept;

            Socket socket = (Socket)typeof(TcpSession).GetField("_socket", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!;

            // The kernel may round or double the requested size, so compare with a socket given the same request.
            using Socket reference = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ReceiveBufferSize = BufferSize,
                SendBufferSize = BufferSize,
            };
            Assert.Equal(reference.ReceiveBufferSize, socket.ReceiveBufferSize);
            Assert.Equal(reference.SendBufferSize, socket.SendBufferSize);
        }
        finally
        {
            listener.Stop();
        }
    }
}
