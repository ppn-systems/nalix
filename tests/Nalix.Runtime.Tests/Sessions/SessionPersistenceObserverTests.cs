// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Connections;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Sessions;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SessionPersistenceObserverTests
{
    [Fact]
    public async Task Observe_WhenConnectionDisposedImmediatelyAfterEvent_PreservesSnapshotForSave()
    {
        byte[] secretBytes = new byte[32];
        secretBytes[0] = 0x5A;
        Bytes32 expectedSecret = new(secretBytes);
        AttributeKey testAttrKey = new(0x7777UL);

        using FakeConnection connection = new()
        {
            Secret = expectedSecret,
            Level = PermissionLevel.USER,
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            UserId = "user-42"
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);
        connection.Attributes[testAttrKey] = "preserved-value";

        TaskCompletionSource<IConnectionSnapshotResult> saveCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncInspectingSessionService sessionService = new(saveCompleted);
        using ConnectionHub hub = new();
        hub.RegisterConnection(connection);

        Type? observerType = typeof(SessionService).Assembly.GetType("Nalix.Runtime.Sessions.SessionPersistenceObserver");
        observerType.Should().NotBeNull();

        using IDisposable observer = (IDisposable)Activator.CreateInstance(
            observerType!,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [hub, sessionService],
            culture: null)!;

        // ConnectionHub.UnregisterConnection fires ConnectionUnregistered, then immediately Disposes the connection synchronously
        hub.UnregisterConnection(connection);

        IConnectionSnapshotResult captured = await saveCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        captured.WasDisposedDuringSave.Should().BeFalse("SaveSessionAsync must receive a non-disposed snapshot even after the live connection is disposed");
        captured.ObservedSecret.Should().Be(expectedSecret, "SaveSessionAsync must observe the connection's Secret before Dispose zeroes it");
        captured.ObservedAttribute.Should().Be("preserved-value", "SaveSessionAsync must observe the connection's Attributes before Dispose returns them to the pool");
    }

    [Fact]
    public void Observe_WhenDatagramConnectionUnregisters_DoesNotPersist()
    {
        byte[] secretBytes = new byte[32];
        secretBytes[0] = 0x5A;
        using DatagramWrapperConnection connection = new();
        connection.Secret = new Bytes32(secretBytes);
        connection.Level = PermissionLevel.USER;
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        using ConnectionHub hub = new();
        bool saveCalled = false;
        RecordingSessionService sessionService = new(() => saveCalled = true);
        using SessionPersistenceObserver observer = new(hub, sessionService);

        MethodInfo? onConnectionClosed = typeof(SessionPersistenceObserver).GetMethod(
            "OnConnectionClosed",
            BindingFlags.Instance | BindingFlags.NonPublic);
        onConnectionClosed.Should().NotBeNull();

        _ = onConnectionClosed!.Invoke(observer, [connection]);

        saveCalled.Should().BeFalse("a datagram session is never resumed, so its snapshot would only take a slot in the session store");
    }

    [Fact]
    public void Observe_WhenAttributesThrowObjectDisposedException_DoesNotThrowOrPersist()
    {
        using ThrowOnAttributesConnection connection = new();
        using ConnectionHub hub = new();
        bool saveCalled = false;
        RecordingSessionService sessionService = new(() => saveCalled = true);
        using SessionPersistenceObserver observer = new(hub, sessionService);

        MethodInfo? onConnectionClosed = typeof(SessionPersistenceObserver).GetMethod(
            "OnConnectionClosed",
            BindingFlags.Instance | BindingFlags.NonPublic);
        onConnectionClosed.Should().NotBeNull();

        Action act = () => onConnectionClosed!.Invoke(observer, [connection]);

        act.Should().NotThrow("concurrent disposal while snapshotting a closing connection must be ignored gracefully");
        saveCalled.Should().BeFalse();
    }

    private interface IConnectionSnapshotResult
    {
        bool WasDisposedDuringSave { get; }

        Bytes32 ObservedSecret { get; }

        object? ObservedAttribute { get; }
    }

    private sealed record ConnectionSnapshotResult(
        bool WasDisposedDuringSave,
        Bytes32 ObservedSecret,
        object? ObservedAttribute) : IConnectionSnapshotResult;

    private sealed class AsyncInspectingSessionService(TaskCompletionSource<IConnectionSnapshotResult> tcs) : ISessionService
    {
        private static readonly AttributeKey s_testKey = new(0x7777UL);

        public async ValueTask SaveSessionAsync(IConnection connection, CancellationToken cancellationToken = default)
        {
            await Task.Delay(30, cancellationToken);
            bool wasDisposed = connection.IsDisposed;
            Bytes32 secret = connection.Secret;
            _ = connection.Attributes.TryGetValue(s_testKey, out object? attr);
            tcs.TrySetResult(new ConnectionSnapshotResult(wasDisposed, secret, attr));
        }

        public ValueTask<SessionScope> ConsumeAsync(ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
            => new(new SessionScope(null));

        public void Dispose() { }
    }

    private sealed class RecordingSessionService(Action onSave) : ISessionService
    {
        public ValueTask SaveSessionAsync(IConnection connection, CancellationToken cancellationToken = default)
        {
            onSave();
            return ValueTask.CompletedTask;
        }

        public ValueTask<SessionScope> ConsumeAsync(ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
            => new(new SessionScope(null));

        public void Dispose() { }
    }

    private sealed class DatagramWrapperConnection : IConnection
    {
        private readonly FakeConnection _inner = new();
        private readonly DatagramTransport _transport;

        public DatagramWrapperConnection() => _transport = new DatagramTransport(_inner.FakeTcp);

        public bool IsDisposed => _inner.IsDisposed;
        public ulong ConnectionId => _inner.ConnectionId;
        public string? UserId { get => _inner.UserId; set => _inner.UserId = value; }
        public long UpTime => _inner.UpTime;
        public long LastPingTime => _inner.LastPingTime;
        public bool ExcludeFromIdleTimeout { get => _inner.ExcludeFromIdleTimeout; set => _inner.ExcludeFromIdleTimeout = value; }
        public IOpCodeExtractor PacketClassifier => _inner.PacketClassifier;
        public INetworkEndpoint NetworkEndpoint => _inner.NetworkEndpoint;
        public IObjectMap<AttributeKey, object> Attributes => _inner.Attributes;
        public ConcurrentDictionary<ushort, object> RateLimitCache => _inner.RateLimitCache;
        public Bytes32 Secret { get => _inner.Secret; set => _inner.Secret = value; }
        public PermissionLevel Level { get => _inner.Level; set => _inner.Level = value; }
        public CipherSuiteType Algorithm { get => _inner.Algorithm; set => _inner.Algorithm = value; }
        public IConnection.ITransport Transport => _transport;
        public int ErrorCount => _inner.ErrorCount;
        public int IdleTimeoutMs => _inner.IdleTimeoutMs;

        public event EventHandler<IConnectionEventArgs>? ConnectionClosed
        {
            add => _inner.ConnectionClosed += value;
            remove => _inner.ConnectionClosed -= value;
        }

        public event EventHandler<IConnectionEventArgs>? MessageProcessing
        {
            add => _inner.MessageProcessing += value;
            remove => _inner.MessageProcessing -= value;
        }

        public event EventHandler<IConnectionEventArgs>? MessageProcessed
        {
            add => _inner.MessageProcessed += value;
            remove => _inner.MessageProcessed -= value;
        }

        public void Disconnect(string? reason = null) => _inner.Disconnect(reason);
        public void IncrementErrorCount() => _inner.IncrementErrorCount();
        public void UpdateIdleTimeout(int newTimeoutMs) => _inner.UpdateIdleTimeout(newTimeoutMs);
        public void Dispose() => _inner.Dispose();

        private sealed class DatagramTransport(IConnection.ITransport inner) : IDatagramTransport
        {
            public TransportFraming Framing => inner.Framing;
            public ISequenceCounter SendSequence => inner.SendSequence;
            public ISequenceCounter ReceiveSequence => inner.ReceiveSequence;
            public uint CurrentSendSequence => inner.CurrentSendSequence;
            public uint CurrentReceiveSequence => inner.CurrentReceiveSequence;
            public uint NextSendSequence() => inner.NextSendSequence();
            public uint NextReceiveSequence() => inner.NextReceiveSequence();
            public void Send(ReadOnlySpan<byte> message) => inner.Send(message);
            public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => inner.SendAsync(message, cancellationToken);
            public ValueTask SendAsync(ReadOnlyMemory<byte> message, DeliveryMethod method, byte channel, CancellationToken cancellationToken = default) => inner.SendAsync(message, cancellationToken);
            public IConnection.ITransport WithDelivery(DeliveryMethod method, byte channel) => this;
            public void BeginReceive(CancellationToken cancellationToken = default) => inner.BeginReceive(cancellationToken);
            public void UseFraming(TransportFraming framing) => inner.UseFraming(framing);
        }
    }

    private sealed class ThrowOnAttributesConnection : IConnection
    {
        private readonly FakeConnection _inner = new();

        public bool IsDisposed => false;
        public ulong ConnectionId => _inner.ConnectionId;
        public string? UserId { get => _inner.UserId; set => _inner.UserId = value; }
        public long UpTime => _inner.UpTime;
        public long LastPingTime => _inner.LastPingTime;
        public bool ExcludeFromIdleTimeout { get => _inner.ExcludeFromIdleTimeout; set => _inner.ExcludeFromIdleTimeout = value; }
        public IOpCodeExtractor PacketClassifier => _inner.PacketClassifier;
        public INetworkEndpoint NetworkEndpoint => _inner.NetworkEndpoint;
        public IObjectMap<AttributeKey, object> Attributes => throw new ObjectDisposedException(nameof(Connection));
        public ConcurrentDictionary<ushort, object> RateLimitCache => _inner.RateLimitCache;
        public Bytes32 Secret { get => _inner.Secret; set => _inner.Secret = value; }
        public PermissionLevel Level { get => _inner.Level; set => _inner.Level = value; }
        public CipherSuiteType Algorithm { get => _inner.Algorithm; set => _inner.Algorithm = value; }
        public IConnection.ITransport Transport => _inner.Transport;
        public int ErrorCount => _inner.ErrorCount;
        public int IdleTimeoutMs => _inner.IdleTimeoutMs;

        public event EventHandler<IConnectionEventArgs>? ConnectionClosed
        {
            add => _inner.ConnectionClosed += value;
            remove => _inner.ConnectionClosed -= value;
        }

        public event EventHandler<IConnectionEventArgs>? MessageProcessing
        {
            add => _inner.MessageProcessing += value;
            remove => _inner.MessageProcessing -= value;
        }

        public event EventHandler<IConnectionEventArgs>? MessageProcessed
        {
            add => _inner.MessageProcessed += value;
            remove => _inner.MessageProcessed -= value;
        }

        public void Disconnect(string? reason = null) => _inner.Disconnect(reason);
        public void IncrementErrorCount() => _inner.IncrementErrorCount();
        public void UpdateIdleTimeout(int newTimeoutMs) => _inner.UpdateIdleTimeout(newTimeoutMs);
        public void Dispose() => _inner.Dispose();
    }
}
