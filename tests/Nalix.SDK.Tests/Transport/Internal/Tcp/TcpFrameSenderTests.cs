// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net.Sockets;
using Nalix.Abstractions.Security;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal.Tcp;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Internal.Tcp;

/// <summary>
/// The pool no longer clears arrays on return (#370), so a lease that carries the plaintext of an
/// encrypted frame must be marked for scrubbing before any step of the send can fail. These tests
/// force a failure before the pipeline runs its own marking (encrypt requested, no cipher suite)
/// and hold an extra reference so the flag can be observed after the sender releases the lease.
/// </summary>
public sealed class TcpFrameSenderTests
{
    [Fact]
    public void Send_WhenEncryptFailsEarly_MarksPlaintextLeaseForScrubbing()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        using TcpFrameSender sender = new(() => null!, options, new SessionState(), (_, _) => { });

        BufferLease lease = NewPlaintextLease();
        lease.Retain();

        Assert.False(sender.Send(lease, encrypt: true));
        Assert.True(lease.ZeroOnDispose);
        lease.Dispose();
    }

    [Fact]
    public void Send_WhenUnencrypted_DoesNotForceScrubbing()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        using TcpFrameSender sender = new(() => null!, options, new SessionState(), (_, _) => { });

        BufferLease lease = NewPlaintextLease();
        lease.Retain();

        _ = sender.Send(lease, encrypt: false);
        Assert.False(lease.ZeroOnDispose);
        lease.Dispose();
    }

    [Fact]
    public async System.Threading.Tasks.Task SendAsync_WhenCancelledBeforeAcquiringLock_DoesNotInvokeOnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        bool errorInvoked = false;
        using TcpFrameSender sender = new(() => null!, options, new SessionState(), (_, _) => errorInvoked = true);

        using System.Threading.CancellationTokenSource cts = new();
        await cts.CancelAsync();

        BufferLease lease = NewPlaintextLease();
        bool sent = await sender.SendAsync(lease, encrypt: false, ct: cts.Token);

        Assert.False(sent);
        Assert.False(errorInvoked, "Pre-lock CancellationToken cancellation must not tear down a healthy session.");
    }

    [Fact]
    public async System.Threading.Tasks.Task SendAsync_WhenSocketIsNotConnectedYet_ReturnsFalseWithoutReportingAnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        bool errorInvoked = false;

        // A socket that exists but has not connected, as while TcpSession.ConnectAsync is still connecting.
        using Socket connecting = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using TcpFrameSender sender = new(() => connecting, options, new SessionState(), (_, _) => errorInvoked = true);

        bool sent = await sender.SendAsync(NewPlaintextLease(), encrypt: false, ct: TestContext.Current.CancellationToken);
        bool sentSync = sender.Send(NewPlaintextLease(), encrypt: false);

        Assert.False(sent);
        Assert.False(sentSync);
        Assert.False(errorInvoked, "A send before the socket connected must not be reported as a transport failure.");
    }

    [Fact]
    public async System.Threading.Tasks.Task SendAsync_WhenSenderIsDisposed_ReturnsFalseWithoutInvokingOnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        Exception? reported = null;
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        TcpFrameSender sender = new(() => socket, options, new SessionState(), (ex, _) => reported = ex);
        sender.Dispose();

        bool sent = await sender.SendAsync(NewPlaintextLease(), encrypt: false, ct: TestContext.Current.CancellationToken);
        bool sentSync = sender.Send(NewPlaintextLease(), encrypt: false);

        Assert.False(sent);
        Assert.False(sentSync);
        Assert.Null(reported);
    }

    [Fact]
    public async System.Threading.Tasks.Task SendAsync_WhenSessionIsDisposed_DoesNotRaiseOnError()
    {
        TcpSession session = new(new TransportOptions { CompressionEnabled = false });
        Exception? reported = null;
        session.OnError += (_, ex) => reported = ex;
        session.Dispose();

        _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(
            () => session.SendAsync(new byte[64], encrypt: false, ct: TestContext.Current.CancellationToken));

        Assert.Null(reported);
    }

    private static BufferLease NewPlaintextLease()
    {
        byte[] frame = new byte[64];
        frame.AsSpan(16).Fill(0x5A);
        return BufferLease.CopyFrom(frame);
    }
}
