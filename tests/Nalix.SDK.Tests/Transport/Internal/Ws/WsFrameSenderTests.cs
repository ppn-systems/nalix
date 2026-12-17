// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Security;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal.Ws;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Internal.Ws;

/// <summary>
/// See <c>TcpFrameSenderTests</c>: a lease holding the plaintext of an encrypted frame must be marked for
/// scrubbing even when the send fails before the pipeline runs.
/// </summary>
public sealed class WsFrameSenderTests
{
    [Fact]
    public void Send_WhenEncryptFailsEarly_MarksPlaintextLeaseForScrubbing()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        using WsFrameSender sender = new(() => null!, options, new SessionState(), (_, _) => { });

        byte[] frame = new byte[64];
        frame.AsSpan(16).Fill(0x5A);
        BufferLease lease = BufferLease.CopyFrom(frame);
        lease.Retain();

        Assert.False(sender.Send(lease, encrypt: true));
        Assert.True(lease.ZeroOnDispose);
        lease.Dispose();
    }

    [Fact]
    public async System.Threading.Tasks.Task SendAsync_WhenCancelledBeforeAcquiringLock_DoesNotInvokeOnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        bool errorInvoked = false;
        using WsFrameSender sender = new(() => null!, options, new SessionState(), (_, _) => errorInvoked = true);

        using System.Threading.CancellationTokenSource cts = new();
        await cts.CancelAsync();

        byte[] frame = new byte[64];
        BufferLease lease = BufferLease.CopyFrom(frame);
        bool sent = await sender.SendAsync(lease, encrypt: false, ct: cts.Token);

        Assert.False(sent);
        Assert.False(errorInvoked, "Pre-lock CancellationToken cancellation must not tear down a healthy WebSocket session.");
    }

    [Fact]
    public async System.Threading.Tasks.Task SendAsync_WhenSocketIsNull_ReturnsFalseWithoutInvokingOnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        Exception? reported = null;
        using WsFrameSender sender = new(() => null!, options, new SessionState(), (ex, _) => reported = ex);

        BufferLease lease = BufferLease.CopyFrom(new byte[64]);
        bool sent = await sender.SendAsync(lease, encrypt: false);

        Assert.False(sent);
        Assert.Null(reported);
    }

    [Fact]
    public void Send_WhenSocketIsNull_ReturnsFalseWithoutInvokingOnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        Exception? reported = null;
        using WsFrameSender sender = new(() => null!, options, new SessionState(), (ex, _) => reported = ex);

        BufferLease lease = BufferLease.CopyFrom(new byte[64]);

        Assert.False(sender.Send(lease, encrypt: false));
        Assert.Null(reported);
    }

    [Fact]
    public void Send_WhenSocketIsNotOpen_ReturnsFalseWithoutInvokingOnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        Exception? reported = null;
        using System.Net.WebSockets.ClientWebSocket socket = new();
        using WsFrameSender sender = new(() => socket, options, new SessionState(), (ex, _) => reported = ex);

        BufferLease lease = BufferLease.CopyFrom(new byte[64]);

        Assert.False(sender.Send(lease, encrypt: false));
        Assert.Null(reported);
    }

    [Fact]
    public void Send_WhenSenderIsDisposed_ReturnsFalseWithoutInvokingOnError()
    {
        TransportOptions options = new() { Algorithm = CipherSuiteType.None, CompressionEnabled = false };
        Exception? reported = null;
        using System.Net.WebSockets.ClientWebSocket socket = new();
        WsFrameSender sender = new(() => socket, options, new SessionState(), (ex, _) => reported = ex);
        sender.Dispose();

        BufferLease lease = BufferLease.CopyFrom(new byte[64]);

        Assert.False(sender.Send(lease, encrypt: false));
        Assert.Null(reported);
    }
}
