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
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(_listener.LocalEndPoint!);
        Connection connection = new(_listener.Accept(), extractor);
        _owned.Add(connection);
        _owned.Add(client);
        return connection;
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
