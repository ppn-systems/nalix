// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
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

    private static BufferLease NewPlaintextLease()
    {
        byte[] frame = new byte[64];
        frame.AsSpan(16).Fill(0x5A);
        return BufferLease.CopyFrom(frame);
    }
}
