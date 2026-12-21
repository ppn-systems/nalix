// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

/// <summary>
/// <see cref="RequestExtensions.TryRequestAsync{TResponse}"/> classifies the outcome instead of throwing: a send that
/// fails with an exception other than <see cref="NetworkException"/> is still a <see cref="RequestOutcomeKind.Failed"/>.
/// </summary>
public sealed class TryRequestSendFailureTests
{
    public static TheoryData<Exception> SendFailures() => new()
    {
        new CipherException("Send sequence counter is approaching overflow."),
        new ArgumentOutOfRangeException("lease", 70_000, "Payload exceeds maximum allowed size 65535."),
    };

    [Theory]
    [MemberData(nameof(SendFailures))]
    public async Task TryRequestAsync_WhenSendThrowsOtherThanNetworkException_ReturnsFailedWithTheError(Exception error)
    {
        ThrowingSession session = new(error);
        TimeSync ping = new();
        ping.Initialize(ControlType.PING, 7, PacketFlags.NONE);

        RequestOutcome<TimeSync> outcome = await session.TryRequestAsync<TimeSync>(ping, RequestOptions.Default.WithTimeout(200));

        Assert.Equal(RequestOutcomeKind.Failed, outcome.Kind);
        Assert.Same(error, outcome.Error);
    }

    private sealed class ThrowingSession(Exception error) : ITransportSession
    {
        public TransportOptions Options { get; } = new();
        public SessionState State { get; } = new();
        public bool IsConnected => true;
        public Func<CancellationToken, Task>? OnReauthenticateAsync { get; set; }
        public Func<CancellationToken, Task>? OnResumedAsync { get; set; }
#pragma warning disable CS0067
        public event EventHandler? OnConnected;
        public event EventHandler? OnReady;
        public event EventHandler<Exception>? OnDisconnected;
        public event EventHandler<IBufferLease>? OnMessageReceived;
        public event EventHandler<Exception>? OnError;
#pragma warning restore CS0067
        public Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task SendAsync(IPacket packet, CancellationToken ct = default) => Task.FromException(error);
        public Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default) => Task.FromException(error);
        public Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.FromException(error);
        public void ResetSequenceCounters() { }
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
