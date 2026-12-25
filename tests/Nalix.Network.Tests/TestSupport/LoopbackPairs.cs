// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;

namespace Nalix.Network.Tests.TestSupport;

/// <summary>Creates connections over loopback sockets without any listener.</summary>
internal sealed class LoopbackPairs : IDisposable
{
    private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly List<IDisposable> _owned = [];

    public LoopbackPairs()
    {
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _listener.Listen(64);
    }

    public Connection Connect(IOpCodeExtractor extractor)
    {
        (Socket server, Socket client) = this.ConnectSockets();
        Connection connection = new(server, extractor);
        _owned.Add(connection);
        _owned.Add(client);
        return connection;
    }

    /// <summary>Connects two sockets, which the caller disposes.</summary>
    public (Socket Server, Socket Client) ConnectSockets()
    {
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(_listener.LocalEndPoint!);
        return (_listener.Accept(), client);
    }

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }

        _listener.Dispose();
    }
}
