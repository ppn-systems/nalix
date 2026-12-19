// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

/// <summary>
/// A server FAIL directive for a pending request fails the call with <see cref="RequestRejectedException"/> instead of
/// waiting out the timeout, but only when the caller opts in. No test waits on the clock: the session answers
/// synchronously from <c>SendAsync</c>, and retry-after hints are zero.
/// </summary>
[Collection(TestCollections.RealServer)]
public sealed class RequestRejectedTests
{
    public RequestRejectedTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    private static Directive Fail(ushort seq, uint opCode, uint retryAfterMs = 0, ProtocolAdvice action = ProtocolAdvice.RETRY, ControlType type = ControlType.FAIL)
    {
        Directive d = new();
        d.Initialize(type, ProtocolReason.RATE_LIMITED, action, seq, controlFlags: ControlFlags.IS_TRANSIENT, arg0: opCode, arg1: retryAfterMs, arg2: 7);
        return d;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestAsync_WithFailOnDirective_ThrowsRejectedWithDirectiveFields(bool direct)
    {
        ScriptedSession session = new(direct, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode, retryAfterMs: 250));

        RequestRejectedException ex = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(60_000).WithFailOnDirective()));

        Assert.Equal(ProtocolReason.RATE_LIMITED, ex.Reason);
        Assert.Equal(ProtocolAdvice.RETRY, ex.Action);
        Assert.Equal(Control.StaticOpCode, ex.OpCode);
        Assert.Equal(TimeSpan.FromMilliseconds(250), ex.RetryAfter);
        Assert.Equal((ushort)7, ex.Credit);
        Assert.True(ex.IsRetryable);
        Assert.Equal(1, session.Sent);
    }

    [Fact]
    public async Task RequestAsync_WithFailOnDirectiveAndPredicate_StillMatchesBySequenceId()
    {
        ScriptedSession session = new(true, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode));

        _ = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(60_000).WithFailOnDirective(), predicate: static _ => true));
    }

    [Fact]
    public async Task RequestAsync_WithExplicitSequenceId_MatchesTheDirective()
    {
        ScriptedSession session = new(true, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode));
        Control request = new();
        PacketHeader header = request.Header;
        header.SequenceId = 4242;
        request.Header = header;

        RequestRejectedException ex = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
            await session.RequestAsync<Control>(request, RequestOptions.Default.WithTimeout(60_000).WithFailOnDirective()));

        Assert.Equal((ushort)4242, ex.SequenceId);
    }

    [Fact]
    public async Task RequestAsync_WithFailOnDirectiveAndOtherSequenceOrOpCode_KeepsWaitingUntilTimeout()
    {
        // Wrong sequence id, wrong opcode, and a non-FAIL type: none may reject this request.
        ScriptedSession session = new(true, (req, _) => null);
        session.Extra = req => new IPacket[]
        {
            Fail((ushort)(req.Header.SequenceId + 1), req.Header.OpCode),
            Fail(req.Header.SequenceId, (ushort)(req.Header.OpCode + 1)),
            Fail(req.Header.SequenceId, req.Header.OpCode, type: ControlType.ERROR),
        };

        _ = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(50).WithFailOnDirective()));
    }

    [Fact]
    public async Task RequestAsync_WithoutOptIn_IgnoresTheDirectiveAndTimesOut()
    {
        ScriptedSession session = new(true, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode));

        _ = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(50)));
    }

    [Fact]
    public async Task RequestAsync_WithRetryOnRejection_RetriesAfterRetryAfterAndSucceeds()
    {
        ScriptedSession session = new(true, (req, attempt) => attempt < 3
            ? Fail(req.Header.SequenceId, req.Header.OpCode, retryAfterMs: 1)
            : new Control { Header = req.Header });

        Control reply = await session.RequestAsync<Control>(
            new Control(), RequestOptions.Default.WithTimeout(60_000).WithRetry(3).WithRetryOnRejection());

        Assert.NotNull(reply);
        Assert.Equal(3, session.Sent);
    }

    [Fact]
    public async Task RequestAsync_WithRetryOnRejection_IsBoundedByRetryCount()
    {
        ScriptedSession session = new(true, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode));

        _ = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(60_000).WithRetry(2).WithRetryOnRejection()));

        Assert.Equal(3, session.Sent);
    }

    [Fact]
    public async Task RequestAsync_WithRetryOnRejectionAndDoNotRetryAdvice_DoesNotResend()
    {
        ScriptedSession session = new(true, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode, action: ProtocolAdvice.DO_NOT_RETRY));

        RequestRejectedException ex = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(60_000).WithRetry(5).WithRetryOnRejection()));

        Assert.False(ex.IsRetryable);
        Assert.Equal(1, session.Sent);
    }

    [Fact]
    public async Task RequestAsync_WithFailOnDirectiveOnly_DoesNotRetry()
    {
        ScriptedSession session = new(true, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode));

        _ = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(60_000).WithRetry(5).WithFailOnDirective()));

        Assert.Equal(1, session.Sent);
    }

    [Fact]
    public async Task RequestAsync_WithRetryOnRejection_CapsRetryAfterAtMaxRetryAfterMs()
    {
        // The server asks for an hour; the cap turns that into 1 ms so the call still finishes at once.
        ScriptedSession session = new(true, (req, attempt) => attempt < 2
            ? Fail(req.Header.SequenceId, req.Header.OpCode, retryAfterMs: 3_600_000)
            : new Control { Header = req.Header });
        RequestOptions options = (RequestOptions.Default.WithTimeout(60_000).WithRetry(1).WithRetryOnRejection()) with { MaxRetryAfterMs = 1 };

        _ = await session.RequestAsync<Control>(new Control(), options);

        Assert.Equal(2, session.Sent);
    }

    [Fact]
    public async Task TryRequestAsync_WhenRejected_ReportsRejectedOutcome()
    {
        ScriptedSession session = new(true, (req, _) => Fail(req.Header.SequenceId, req.Header.OpCode));

        RequestOutcome<Control> outcome = await session.TryRequestAsync<Control>(
            new Control(), RequestOptions.Default.WithTimeout(60_000).WithFailOnDirective());

        Assert.Equal(RequestOutcomeKind.Rejected, outcome.Kind);
        Assert.IsType<RequestRejectedException>(outcome.Error);
    }

    [Fact]
    public void Validate_WithNegativeMaxRetryAfter_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() => (RequestOptions.Default with { MaxRetryAfterMs = -1 }).Validate());

    /// <summary>Answers each sent request synchronously, before the awaiting side has even started waiting.</summary>
    private sealed class ScriptedSession(bool direct, Func<IPacket, int, IPacket?> reply) : TransportSession
    {
        private readonly bool _direct = direct;

        public int Sent { get; private set; }
        public Func<IPacket, IPacket[]>? Extra { get; set; }

        internal override bool HasDirectPendingDispatch => _direct;
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

#pragma warning disable CS0067
        public override event EventHandler? OnConnected;
        public override event EventHandler<Exception>? OnDisconnected;
        public override event EventHandler<IBufferLease>? OnMessageReceived;
        public override event EventHandler<Exception>? OnError;
#pragma warning restore CS0067

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;
        public override Task DisconnectAsync() => Task.CompletedTask;
        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendAsync(packet, null, ct);
        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;
        public override void ResetSequenceCounters() { }
        protected override void Dispose(bool disposing) { }

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            this.Sent++;
            List<IPacket> replies = new();
            if (this.Extra is not null)
            {
                replies.AddRange(this.Extra(packet));
            }

            IPacket? one = reply(packet, this.Sent);
            if (one is not null)
            {
                replies.Add(one);
            }

            foreach (IPacket r in replies)
            {
                using BufferLease lease = BufferLease.CopyFrom(r.Serialize());
                if (_direct)
                {
                    this.DispatchPendingMessage(lease);
                }
                else
                {
                    OnMessageReceived?.Invoke(this, lease);
                }
            }

            return Task.CompletedTask;
        }
    }
}
