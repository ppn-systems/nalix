// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;
using NSubstitute;
using Xunit;

namespace Nalix.Hosting.Tests.Protocols;

/// <summary>Which frames the processor needs the connection secret for, and what it does with each kind.</summary>
[Collection(TestCollections.RealServer)]
public sealed class DefaultFrameProcessorSecretTests
{
    private static readonly byte[] s_secret = CreateSecret();

    [Fact]
    public void ProcessFrame_WhenEncryptedBeforeTheHandshake_RefusesAndCountsAnError()
    {
        using Scope scope = new();

        scope.Process(Encrypt(new byte[32], new byte[32]));

        scope.Protocol.DidNotReceive().ProcessMessage(Arg.Any<object?>(), Arg.Any<IConnectionEventArgs>());
        Assert.Equal(1, scope.Connection.ErrorCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessFrame_WhenTheSecretIsSet_ForwardsTheFrame(bool encrypted)
    {
        using Scope scope = new();
        scope.Connection.Secret = new Bytes32(s_secret);

        scope.Process(encrypted ? Encrypt(new byte[PacketHeader.Size + 4], s_secret) : new byte[PacketHeader.Size + 4]);

        scope.Protocol.Received(1).ProcessMessage(Arg.Any<object?>(), Arg.Any<IConnectionEventArgs>());
        Assert.Equal(0, scope.Connection.ErrorCount);
    }

    [Fact]
    public void ProcessFrame_WhenShorterThanAHeader_DropsItWithoutAnException()
    {
        using Scope scope = new();

        scope.Process(new byte[PacketHeader.Size - 1]);

        scope.Protocol.DidNotReceive().ProcessMessage(Arg.Any<object?>(), Arg.Any<IConnectionEventArgs>());
        Assert.Equal(1, scope.Connection.ErrorCount);
        Assert.Empty(scope.Logger.Exceptions);
    }

    private static byte[] CreateSecret()
    {
        byte[] secret = new byte[Bytes32.Size];
        secret.AsSpan().Fill(0x7A);
        return secret;
    }

    private static byte[] Encrypt(byte[] frame, byte[] key)
    {
        using BufferLease plain = BufferLease.CopyFrom(frame);
        using IBufferLease sealedFrame = FrameCipher.EncryptFrame(plain.AsRef(), key, seq: 1u, CipherSuiteType.Chacha20Poly1305);
        return sealedFrame.Span.ToArray();
    }

    private sealed class Scope : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        public Scope()
        {
            EnsurePools();

            this.Connection = new Connection(_socket, Substitute.For<IOpCodeExtractor>(), new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0))
            {
                Algorithm = CipherSuiteType.Chacha20Poly1305,
            };
        }

        public Connection Connection { get; }

        public IProtocol Protocol { get; } = Substitute.For<IProtocol>();

        public ExceptionLogger Logger { get; } = new();

        public void Process(byte[] frame)
        {
            DefaultFrameProcessor processor = new(this.Logger, this.Protocol);
            ConnectionEventArgs args = this.Connection.AcquireEventArgs();
            args.Initialize(BufferLease.CopyFrom(frame), this.Connection);

            try
            {
                processor.ProcessFrame(this, args);
            }
            finally
            {
                args.Dispose();
            }
        }

        // The shared pool manager is set once per process and other tests clear InstanceManager, so take the one in
        // place and register it again when it is gone.
        private static void EnsurePools()
        {
            try
            {
                ObjectPoolManager.Configure(new ObjectPoolManager());
            }
            catch (InvalidOperationException)
            {
                // Already configured by another test of this process.
            }

            if (InstanceManager.Instance.GetExistingInstance<IObjectPoolManager>() is null)
            {
                InstanceManager.Instance.Register<IObjectPoolManager>(ObjectPoolManager.Shared);
                InstanceManager.Instance.Register(ObjectPoolManager.Shared);
            }
        }

        public void Dispose()
        {
            this.Connection.Dispose();
            _socket.Dispose();
        }
    }

    private sealed class ExceptionLogger : ILogger
    {
        public List<Exception> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                this.Exceptions.Add(exception);
            }
        }
    }
}
