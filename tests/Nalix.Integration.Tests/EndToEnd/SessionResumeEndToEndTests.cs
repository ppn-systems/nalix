// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Reflection;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Codec.DataFrames;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Sequencing;
using Nalix.Framework.Identifiers;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Options;
using Nalix.Environment.Configuration;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Tests.Shared;
using Xunit;

namespace Nalix.Integration.Tests.EndToEnd;

/// <summary>
/// Resume scenarios over loopback: a real server with sessions enabled, driven by the public SDK client.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class SessionResumeEndToEndTests : IDisposable
{
    private const string Host = "127.0.0.1";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(15);
    private static readonly RequestOptions s_request = RequestOptions.Default.WithTimeout(5_000).WithEncrypt();

    private readonly NetworkConfigSnapshot _configSnapshot = new();
    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"nalix-resume-{Guid.NewGuid():N}.private");

    public SessionResumeEndToEndTests()
    {
        File.WriteAllText(_certificatePath, "0000000000000000000000000000000000000000000000000000000000000001");
        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Host = Host;

        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    public void Dispose()
    {
        _configSnapshot.Dispose();
        File.Delete(_certificatePath);
        InstanceManager.Instance.Clear(dispose: false);
    }

    [Fact]
    public async Task ResumeSessionAsync_WhenTokenUnknown_ReturnsSessionExpiredPromptly()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await this.StartServerAsync(port);

        using TcpSession client = new(CreateOptions(port));
        await HandshakeAndExchangeAsync(client);

        // Forget the server-side session: the token is now unknown to the server.
        await client.DisconnectAsync().WaitAsync(s_timeout);
        await client.ConnectAsync().WaitAsync(s_timeout);
        client.State.SessionToken = Snowflake.NewId(SnowflakeType.Session).ToUInt64();

        Stopwatch clock = Stopwatch.StartNew();
#pragma warning disable CS0612
        ProtocolReason reason = await client.ResumeSessionAsync().AsTask().WaitAsync(s_timeout);
#pragma warning restore CS0612
        clock.Stop();

        Assert.Equal(ProtocolReason.SESSION_EXPIRED, reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Rejection took {clock.Elapsed}; expected the server's reply, not the resume timeout.");
    }

    [Fact]
    public async Task ConnectWithResumeDetailedAsync_WhenTokenExpired_FallsBackToHandshake()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await this.StartServerAsync(port);

        using TcpSession client = new(CreateOptions(port));
        await HandshakeAndExchangeAsync(client);

        await client.DisconnectAsync().WaitAsync(s_timeout);
        client.State.SessionToken = Snowflake.NewId(SnowflakeType.Session).ToUInt64();

        Stopwatch clock = Stopwatch.StartNew();
        ProtocolReason reason = await client.ConnectWithResumeDetailedAsync().AsTask().WaitAsync(s_timeout);
        clock.Stop();

        Assert.Equal(ProtocolReason.SESSION_EXPIRED, reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Fallback took {clock.Elapsed}; expected the server's reply, not the resume timeout.");
        Assert.True(client.State.EncryptionEnabled);

        EchoPacket response = await client.RequestAsync<EchoPacket>(
            new EchoPacket { Sequence = 5, Text = "fallback" }, s_request).AsTask().WaitAsync(s_timeout);
        Assert.Equal("FALLBACK", response.Text);

        await client.DisconnectAsync().WaitAsync(s_timeout);
    }

    [Fact]
    public async Task ResumeSessionAsync_WhenOriginalConnectionStillOpen_MovesSessionAndKeepsExchanging()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await this.StartServerAsync(port);

        using TcpSession original = new(CreateOptions(port));
        await HandshakeAndExchangeAsync(original);

        TaskCompletionSource originalClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        original.OnDisconnected += (_, _) => originalClosed.TrySetResult();

        // The client moves to a new socket while the server still holds the old one open,
        // carrying its key, token and counters over as a resume does.
        using TcpSession moved = new(CreateOptions(port));
        await moved.ConnectAsync().WaitAsync(s_timeout);
        moved.State.SessionToken = original.State.SessionToken;
        moved.State.Secret = original.State.Secret;
        SenderSequence(moved).Reset(SenderSequence(original).Current());
        ReaderSequence(moved).Reset(ReaderSequence(original).Current());

#pragma warning disable CS0612
        ProtocolReason reason = await moved.ResumeSessionAsync().AsTask().WaitAsync(s_timeout);
#pragma warning restore CS0612
        Assert.Equal(ProtocolReason.NONE, reason);

        // The server's replies continue after the ones the client already received on the old socket.
        int received = 0;
        TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = moved.On<EchoPacket>(packet =>
        {
            if (Interlocked.Increment(ref received) == 3)
            {
                _ = all.TrySetResult();
            }
        });
        await moved.SendAsync(new EchoBatchRequest { Count = 3 }, encrypt: true).WaitAsync(s_timeout);
        await all.Task.WaitAsync(s_timeout);

        await originalClosed.Task.WaitAsync(s_timeout);

        // Closing the original did not save the session again under its old token.
        using TcpSession stale = new(CreateOptions(port));
        await stale.ConnectAsync().WaitAsync(s_timeout);
        stale.State.SessionToken = original.State.SessionToken;
        stale.State.Secret = original.State.Secret;
#pragma warning disable CS0612
        Assert.Equal(ProtocolReason.SESSION_EXPIRED, await stale.ResumeSessionAsync().AsTask().WaitAsync(s_timeout));
#pragma warning restore CS0612

        await moved.DisconnectAsync().WaitAsync(s_timeout);
    }

    [Fact]
    public async Task ResumeSessionAsync_AfterReconnect_ResumesAndKeepsExchanging()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await this.StartServerAsync(port);
        IConnectionHub hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>()!;

        using TcpSession client = new(CreateOptions(port));
        await HandshakeAndExchangeAsync(client);
        await client.DisconnectAsync().WaitAsync(s_timeout);

        // Resume the session the server saved when it saw the disconnect.
        Stopwatch waited = Stopwatch.StartNew();
        while (hub.Count != 0 && waited.Elapsed < s_timeout)
        {
            await Task.Delay(20);
        }

        await client.ConnectAsync().WaitAsync(s_timeout);
#pragma warning disable CS0612
        ProtocolReason reason = await client.ResumeSessionAsync().AsTask().WaitAsync(s_timeout);
#pragma warning restore CS0612
        Assert.Equal(ProtocolReason.NONE, reason);

        int received = 0;
        TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = client.On<EchoPacket>(packet =>
        {
            if (Interlocked.Increment(ref received) == 3)
            {
                _ = all.TrySetResult();
            }
        });
        await client.SendAsync(new EchoBatchRequest { Count = 3 }, encrypt: true).WaitAsync(s_timeout);
        await all.Task.WaitAsync(s_timeout);

        await client.DisconnectAsync().WaitAsync(s_timeout);
    }

    private static async Task HandshakeAndExchangeAsync(TcpSession client)
    {
        await client.ConnectAsync().WaitAsync(s_timeout);
        await client.HandshakeAsync().AsTask().WaitAsync(s_timeout);

        // Encrypted server replies advance the client's receive counter, as in a long-lived session.
        // Plain echo replies are not sequenced, so the batch handler (which replies encrypted) is used.
        int received = 0;
        TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = client.On<EchoPacket>(packet =>
        {
            if (Interlocked.Increment(ref received) == 5)
            {
                _ = all.TrySetResult();
            }
        });
        await client.SendAsync(new EchoBatchRequest { Count = 5 }, encrypt: true).WaitAsync(s_timeout);
        await all.Task.WaitAsync(s_timeout);

        Assert.True(ReceiveSequence(client) >= 5, "The client's receive counter must be warm before the resume attempt.");
    }

    private static uint ReceiveSequence(TcpSession client) => ReaderSequence(client).Current();

    private static SequenceCounter ReaderSequence(TcpSession client) => FieldSequence(client, "_reader");

    private static SequenceCounter SenderSequence(TcpSession client) => FieldSequence(client, "_sender");

    private static SequenceCounter FieldSequence(TcpSession client, string field)
    {
        object part = typeof(TcpSession).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        return (SequenceCounter)part.GetType().GetProperty("Sequence", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(part)!;
    }

    private static TransportOptions CreateOptions(ushort port) => new()
    {
        Address = Host,
        Port = port,
        CompressionEnabled = false,
        ConnectTimeoutMillis = 5_000,
        ResumeTimeoutMillis = 3_000,
    };

    private async Task<NetworkApplication> StartServerAsync(ushort port)
    {
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.UseSecureConnections(_certificatePath).UseTimeSync();
        _ = builder.UseSessions();
        _ = builder.MapHandlers(typeof(EchoHandlers));
        _ = builder.MapTcp<DefaultProtocol>().OnPort(port).Bind();

        NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(s_timeout);
        return app;
    }
}
