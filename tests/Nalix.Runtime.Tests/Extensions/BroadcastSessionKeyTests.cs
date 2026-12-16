// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Extensions;

/// <summary>
/// The hub registers a connection when it is accepted, before its handshake: until then it has no session key, so an
/// encrypted broadcast must not reach it sealed under the all-zero key.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class BroadcastSessionKeyTests
{
    [Fact]
    public async Task BroadcastAsync_ToAConnectionWithoutASessionKey_SkipsItAndSendsToTheOthers()
    {
        using FakeConnection pending = new() { Algorithm = CipherSuiteType.Chacha20Poly1305 };
        using FakeConnection keyed = CreateKeyedConnection();
        FanOutBroadcaster hub = new(pending, keyed);

        await hub.BroadcastAsync(new MarkerPacket(7), enableEncrypt: true);

        Assert.Empty(pending.FakeTcp.SentMessages);
        Assert.Equal(0u, pending.FakeTcp.SendSequence.Current());
        AssertDecryptsTo(keyed, 7);
    }

    [Fact]
    public async Task MulticastAsync_ToAConnectionWithoutASessionKey_SkipsIt()
    {
        using FakeConnection pending = new() { Algorithm = CipherSuiteType.Chacha20Poly1305 };
        using FakeConnection keyed = CreateKeyedConnection();
        FanOutBroadcaster hub = new(pending, keyed);

        await hub.MulticastAsync(new NoGroups(), "room", new MarkerPacket(8), enableEncrypt: true);

        Assert.Empty(pending.FakeTcp.SentMessages);
        AssertDecryptsTo(keyed, 8);
    }

    [Fact]
    public async Task MulticastExceptAsync_ToAConnectionWithoutASessionKey_SkipsIt()
    {
        using FakeConnection pending = new() { Algorithm = CipherSuiteType.Chacha20Poly1305 };
        using FakeConnection keyed = CreateKeyedConnection();
        using FakeConnection excluded = CreateKeyedConnection();
        FanOutBroadcaster hub = new(pending, keyed);

        await hub.MulticastExceptAsync(new NoGroups(), "room", excluded, new MarkerPacket(9), enableEncrypt: true);

        Assert.Empty(pending.FakeTcp.SentMessages);
        AssertDecryptsTo(keyed, 9);
    }

    [Fact]
    public async Task BroadcastAsync_UnencryptedToAConnectionWithoutASessionKey_SendsTheFrame()
    {
        using FakeConnection pending = new();
        FanOutBroadcaster hub = new(pending);

        await hub.BroadcastAsync(new MarkerPacket(3), enableEncrypt: false);

        byte[] message = Assert.Single(pending.FakeTcp.SentMessages);
        Assert.Equal(MarkerPacket.Size, message.Length);
        Assert.Equal((byte)3, message[^1]);
    }

    private static FakeConnection CreateKeyedConnection()
    {
        byte[] key = new byte[32];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + 1);
        }

        return new FakeConnection { Secret = new Bytes32(key), Algorithm = CipherSuiteType.Chacha20Poly1305 };
    }

    private static void AssertDecryptsTo(FakeConnection connection, byte marker)
    {
        IBufferLease frame = BufferLease.CopyFrom(Assert.Single(connection.FakeTcp.SentMessages));
        IBufferLease original = frame;
        try
        {
            Assert.True(FramePipeline.TryProcessInbound(ref frame, connection.Secret.AsSpan(), connection.Algorithm, out uint? seq));
            Assert.Equal(1u, seq);
            Assert.Equal(marker, frame.Span[^1]);
        }
        finally
        {
            if (!ReferenceEquals(frame, original))
            {
                frame.Dispose();
            }

            original.Dispose();
        }
    }

    private sealed class MarkerPacket(byte marker) : IPacket
    {
        public const int Size = 32;

        public int Length => Size;

        public PacketHeader Header { get; set; }

        public byte[] Serialize() => throw new NotSupportedException();

        public int Serialize(Span<byte> buffer)
        {
            buffer[..Size].Clear();
            buffer[Size - 1] = marker;
            return Size;
        }
    }

    /// <summary>Hands the frame to every connection it holds, as the hub does for its registered connections.</summary>
    private sealed class FanOutBroadcaster(params FakeConnection[] connections) : IConnectionBroadcaster
    {
        public Task BroadcastAsync<TState, TSender>(TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.SendToAll(state, sender, cancellationToken);

        public Task MulticastAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.SendToAll(state, sender, cancellationToken);

        public Task MulticastExceptAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.SendToAll(state, sender, cancellationToken);

        public Task BroadcastAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastAsync(IConnectionGroupRegistry groupProvider, string groupName, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastExceptAsync(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task BroadcastWhereAsync(ReadOnlyMemory<byte> message, Func<IConnection, bool> predicate, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private async Task SendToAll<TState, TSender>(TState state, TSender sender, CancellationToken cancellationToken)
            where TSender : struct, IConnectionSender<TState>
        {
            foreach (FakeConnection connection in connections)
            {
                await sender.SendAsync(connection, ref state, cancellationToken);
            }
        }
    }

    private sealed class NoGroups : IConnectionGroupRegistry
    {
        public Task AddToGroupAsync(string groupName, IConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveFromGroupAsync(string groupName, IConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveFromAllGroupsAsync(IConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyCollection<IConnection> GetGroupMembers(string groupName) => [];
    }
}
