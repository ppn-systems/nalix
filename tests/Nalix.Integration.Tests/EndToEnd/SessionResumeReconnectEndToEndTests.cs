// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Options;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Tests.Shared;
using Xunit;

namespace Nalix.Integration.Tests.EndToEnd;

/// <summary>
/// One client that reconnects and resumes in a row, while the server may still be closing its previous connection.
/// </summary>
/// <remarks>Set <c>NALIX_RESUME_ITERATIONS</c> for a longer run.</remarks>
[Collection(TestCollections.NetworkConfig)]
public sealed class SessionResumeReconnectEndToEndTests : IDisposable
{
    private const string Host = "127.0.0.1";
    private const int BatchSize = 5;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(15);

    private readonly ITestOutputHelper _output;
    private readonly NetworkConfigSnapshot _configSnapshot = new();
    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"nalix-reconnect-{Guid.NewGuid():N}.private");

    public SessionResumeReconnectEndToEndTests(ITestOutputHelper output)
    {
        _output = output;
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
    public async Task SessionResume_WhenReconnectingInARow_AlwaysContinuesTheSession()
    {
        int iterations = int.TryParse(
            System.Environment.GetEnvironmentVariable("NALIX_RESUME_ITERATIONS"), CultureInfo.InvariantCulture, out int set) ? set : 25;

        ushort port = (ushort)TestPorts.Next();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.UseSecureConnections(_certificatePath).UseSessions();
        _ = builder.MapHandlers(typeof(EchoHandlers));
        _ = builder.MapTcp<DefaultProtocol>().OnPort(port).Bind();
        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(s_timeout);

        using ReplayCounter rejected = new();
        using TcpSession client = new(new TransportOptions
        {
            Address = Host,
            Port = port,
            CompressionEnabled = false,
            ConnectTimeoutMillis = 5_000,
            ResumeTimeoutMillis = 3_000,
        });
        await client.ConnectAsync().WaitAsync(s_timeout);
        await client.HandshakeAsync().AsTask().WaitAsync(s_timeout);

        int received = 0;
        int expected = 0;
        TaskCompletionSource batch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = client.On<EchoPacket>(packet =>
        {
            if (Interlocked.Increment(ref received) == Volatile.Read(ref expected))
            {
                _ = Volatile.Read(ref batch).TrySetResult();
            }
        });

        List<string> failures = [];
        Stopwatch clock = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            await ExchangeAsync();
            await client.DisconnectAsync().WaitAsync(s_timeout);
            await client.ConnectAsync().WaitAsync(s_timeout);

            string? failure = null;
            try
            {
#pragma warning disable CS0612
                ProtocolReason reason = await client.ResumeSessionAsync().AsTask().WaitAsync(s_timeout);
#pragma warning restore CS0612
                failure = reason == ProtocolReason.NONE ? null : reason.ToString();
            }
            catch (Exception ex)
            {
                failure = ex.GetType().Name;
            }

            if (failure is not null)
            {
                // Start a new session and carry on, so that one run counts every failed resume.
                failures.Add($"{i}: {failure}");
                await client.DisconnectAsync().WaitAsync(s_timeout);
                await client.ConnectAsync().WaitAsync(s_timeout);
                await client.HandshakeAsync().AsTask().WaitAsync(s_timeout);
            }
        }

        await ExchangeAsync();
        await client.DisconnectAsync().WaitAsync(s_timeout);

        _output.WriteLine($"resumes={iterations} failed={failures.Count} rejected={rejected.Count} elapsed={clock.Elapsed}");
        Assert.True(failures.Count == 0, $"{failures.Count}/{iterations} resumes failed: {string.Join(", ", failures)}");
        Assert.Equal(0, rejected.Count);

        // Traffic both ways: the server accepts the request, and the client accepts each sequenced reply.
        async Task ExchangeAsync()
        {
            Volatile.Write(ref batch, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref expected, Volatile.Read(ref received) + BatchSize);
            await client.SendAsync(new EchoBatchRequest { Count = BatchSize }, encrypt: true).WaitAsync(s_timeout);
            await batch.Task.WaitAsync(s_timeout);
        }
    }

    /// <summary>Counts the frames the client's receive check rejects.</summary>
    private sealed class ReplayCounter : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> _subscriptions = [];
        private readonly IDisposable _all;
        private int _count;

        public ReplayCounter() => _all = DiagnosticListener.AllListeners.Subscribe(this);

        public int Count => Volatile.Read(ref _count);

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == Nalix.SDK.DiagnosticsEvents.ListenerName)
            {
                _subscriptions.Add(value.Subscribe(this, static _ => true));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == Nalix.SDK.DiagnosticsEvents.Frames.ReplayRejected)
            {
                _ = Interlocked.Increment(ref _count);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            _all.Dispose();
            foreach (IDisposable subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
