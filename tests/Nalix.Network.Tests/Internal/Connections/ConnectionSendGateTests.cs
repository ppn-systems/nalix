// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using FluentAssertions;
using Nalix.Network.Internal.Connections;

namespace Nalix.Network.Tests.Internal.Connections;

public sealed class ConnectionSendGateTests
{
    [Fact]
    public void ReleaseTimeout_WhileConnectionIsOpen_KeepsSourceForNextSend()
    {
        ConnectionSendGate gate = new();
        ConnectionBacking? backing = new();
        CancellationTokenSource first = gate.AcquireTimeout(60_000, CancellationToken.None, out bool pooled)!;

        gate.ReleaseTimeout(first, pooled, ref backing);

        CancellationTokenSource? second = gate.AcquireTimeout(60_000, CancellationToken.None, out _);
        _ = second.Should().BeSameAs(first);
        second!.Dispose();
    }

    [Fact]
    public void ReleaseTimeout_AfterConnectionClosed_DisposesSource()
    {
        ConnectionSendGate gate = new();
        ConnectionBacking? closed = null;
        CancellationTokenSource source = gate.AcquireTimeout(60_000, CancellationToken.None, out bool pooled)!;

        gate.ReleaseTimeout(source, pooled, ref closed);

        Func<CancellationToken> readToken = () => source.Token;
        _ = readToken.Should().Throw<ObjectDisposedException>("a closed connection never disposes its kept source again");
    }

    [Fact]
    public void TryEnterPending_WhenLimitReached_RefusesUntilOneLeaves()
    {
        ConnectionSendGate gate = new();

        _ = gate.TryEnterPending(1).Should().BeTrue();
        _ = gate.TryEnterPending(1).Should().BeFalse();

        gate.LeavePending();
        _ = gate.TryEnterPending(1).Should().BeTrue("a refused send must not stay counted");
    }
}
