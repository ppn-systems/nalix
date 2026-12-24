// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.Environment.Time;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Internal;

[Collection(TestCollections.RealServer)]
public sealed class ReconnectSupervisorTests : IDisposable
{
    public ReconnectSupervisorTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        TestEnvironment.SetupCertificate();
    }

    [Fact]
    public async Task ReconnectLoop_WhenConnectionDropsDuringReauthCallback_ReconnectsAgain()
    {
        int port = TestEnvironment.GetFreePort();

        using NetworkApplication app0 = BuildSecureServer(port);
        await app0.ActivateAsync();

        using TcpSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            ServerPublicKey = TestEnvironment.GetServerPublicKey(),
            AutoReconnectEnabled = true,
            ReconnectBaseDelayMillis = 50,
            ReconnectMaxDelayMillis = 200,
        });

        int drops = 0;
        int reauthCalls = 0;
        NetworkApplication? app2 = null;
        TaskCompletionSource dropDuringCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int dropsAtCallbackStart = -1;
        NetworkApplication? app1 = null;

        session.OnDisconnected += (_, _) =>
        {
            int seen = Interlocked.Increment(ref drops);
            int baseline = Volatile.Read(ref dropsAtCallbackStart);
            if (baseline >= 0 && seen > baseline)
            {
                _ = dropDuringCallback.TrySetResult();
            }
        };

        session.OnReauthenticateAsync = async _ =>
        {
            if (Interlocked.Increment(ref reauthCalls) != 1)
            {
                return;
            }

            Volatile.Write(ref dropsAtCallbackStart, Volatile.Read(ref drops));

            // The connection dies while the supervisor is still inside the callback; the callback swallows it.
            await app1!.DeactivateAsync();
            await dropDuringCallback.Task.WaitAsync(TimeSpan.FromSeconds(10));
            app2 = BuildSecureServer(port);
            await app2.ActivateAsync();
        };

        try
        {
            await session.ConnectAsync();
            Assert.True(session.IsConnected);

            // First drop starts the reconnect loop; app1 takes over the port for the first reconnect.
            await app0.DeactivateAsync();
            app1 = BuildSecureServer(port);
            await app1.ActivateAsync();

            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline && !(Volatile.Read(ref reauthCalls) >= 2 && session.IsConnected))
            {
                await Task.Delay(50);
            }

            Assert.True(
                Volatile.Read(ref reauthCalls) >= 2 && session.IsConnected,
                "Supervisor published ready on a dead session and never reconnected.");
        }
        finally
        {
            await session.DisconnectAsync();
            if (app1 is not null)
            {
                await app1.DeactivateAsync();
                app1.Dispose();
            }

            if (app2 is not null)
            {
                await app2.DeactivateAsync();
                app2.Dispose();
            }
        }
    }

    [Fact]
    public async Task ReconnectLoop_WhenEveryReconnectDropsRightAfterResume_GivesUpAfterMaxAttempts()
    {
        // Each reconnect resumes and then drops before ready is published, like a flapping server.
        // The fake stops dropping after many attempts so a supervisor that never gives up eventually reports ready.
        using FlappingSession session = new(maxAttempts: 3, dropsBeforeStable: 50);
        session.State.SessionToken = 42;
        session.State.Secret = Bytes32.Parse(new string('5', 64));

        await session.ConnectAsync();
        session.RaiseDrop();

        // Captured inside the first resume callback, while the reconnect loop is certainly still in flight.
        Task ready = await session.ReadyDuringFirstReconnect.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Exception? error = await Record.ExceptionAsync(() => ready.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(
            error is TimeoutException && error.Message.StartsWith("Auto-reconnect gave up", StringComparison.Ordinal),
            $"Expected the supervisor to give up after 3 attempts, but it made {Volatile.Read(ref session.ConnectCalls) - 1} reconnect(s) and ended with: {error?.GetType().Name ?? "ready"}.");
        Assert.Equal(1 + 3, Volatile.Read(ref session.ConnectCalls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectLoop_WhenCallbackThrowsObjectDisposedOnce_BecomesReadyOnNextAttempt(bool resume)
    {
        await using CallbackScenario scenario = await CallbackScenario.StartAsync(resume, maxAttempts: 7);
        TransportSession session = scenario.Session;
        int calls = 0;
        TaskCompletionSource<Task> readyDuringReconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SetCallback(session, resume, ct =>
        {
            _ = readyDuringReconnect.TrySetResult(session.WaitUntilReadyAsync(CancellationToken.None));
            return Interlocked.Increment(ref calls) == 1
                ? Task.FromException(new ObjectDisposedException("applicationResource"))
                : Task.CompletedTask;
        });

        scenario.Drop();
        Task ready = await readyDuringReconnect.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.True(session.IsConnected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectLoop_WhenCallbackAlwaysThrowsObjectDisposed_GivesUpAfterMaxAttempts(bool resume)
    {
        await using CallbackScenario scenario = await CallbackScenario.StartAsync(resume, maxAttempts: 3);
        TransportSession session = scenario.Session;
        int calls = 0;
        ObjectDisposedException failure = new("applicationResource");
        TaskCompletionSource<Task> readyDuringReconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SetCallback(session, resume, ct =>
        {
            _ = readyDuringReconnect.TrySetResult(session.WaitUntilReadyAsync(CancellationToken.None));
            _ = Interlocked.Increment(ref calls);
            return Task.FromException(failure);
        });

        scenario.Drop();
        Task ready = await readyDuringReconnect.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Exception? error = await Record.ExceptionAsync(
            () => ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        TimeoutException timeout = Assert.IsType<TimeoutException>(error);
        Assert.Equal("Auto-reconnect gave up after 3 attempt(s).", timeout.Message);
        Assert.Equal(3, Volatile.Read(ref calls));
        Assert.Equal(3, _diagnostics.Events.Count(e => e.Name == DiagnosticsEvents.Reconnect.AttemptFailed && ReferenceEquals(e.Log.Exception, failure)));
        Assert.Contains(_diagnostics.Events, e => e.Name == DiagnosticsEvents.Reconnect.GaveUp);
    }

    [Fact]
    public async Task ReconnectLoop_WhenSessionDisposedWhileCallbackRuns_EndsWithoutAnotherConnect()
    {
        using FlappingSession session = new(maxAttempts: 3, dropsBeforeStable: 0);
        session.State.SessionToken = 42;
        session.State.Secret = Bytes32.Parse(new string('5', 64));
        TaskCompletionSource<Task> readyDuringReconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnResumedAsync = async ct =>
        {
            _ = readyDuringReconnect.TrySetResult(session.WaitUntilReadyAsync(CancellationToken.None));
            await release.Task;
            throw new ObjectDisposedException("applicationResource");
        };

        await session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        session.RaiseDrop();
        Task ready = await readyDuringReconnect.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        session.Dispose();
        release.SetResult();
        Exception? error = await Record.ExceptionAsync(
            () => ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        _ = Assert.IsType<OperationCanceledException>(error);
        Assert.Equal(1 + 1, Volatile.Read(ref session.ConnectCalls));
    }

    // A resumed reconnect runs OnResumedAsync; a fresh handshake runs OnReauthenticateAsync.
    private static void SetCallback(TransportSession session, bool resume, Func<CancellationToken, Task> callback)
    {
        if (resume)
        {
            session.OnResumedAsync = callback;
        }
        else
        {
            session.OnReauthenticateAsync = callback;
        }
    }

    private static NetworkApplication BuildSecureServer(int port)
    {
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseSecureConnections();
        builder.UseSystemControl();
        builder.UseTimeSync();
        return builder.Build();
    }

    // Subscribes to every SDK diagnostic while these tests run, so the diagnostics on the reconnect, resume,
    // handshake and request paths they take are built and written (and cannot throw) instead of skipped.
    private readonly DiagnosticCapture _diagnostics = new(string.Empty);

    public void Dispose()
    {
        _diagnostics.Dispose();
        Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);
    }

    /// <summary>
    /// A connected session whose next reconnect runs the chosen callback. The resume case uses
    /// <see cref="FlappingSession"/>, so the resume answer is under the test's control; the handshake case
    /// uses a real server with resume turned off.
    /// </summary>
    private sealed class CallbackScenario(TransportSession session, Action drop, NetworkApplication? server) : IAsyncDisposable
    {
        public TransportSession Session { get; } = session;

        public void Drop() => drop();

        public static async Task<CallbackScenario> StartAsync(bool resume, int maxAttempts)
        {
            if (resume)
            {
                FlappingSession flapping = new(maxAttempts, dropsBeforeStable: 0);
                flapping.State.SessionToken = 42;
                flapping.State.Secret = Bytes32.Parse(new string('5', 64));
                await flapping.ConnectAsync(ct: TestContext.Current.CancellationToken);
                return new CallbackScenario(flapping, flapping.RaiseDrop, server: null);
            }

            int port = TestEnvironment.GetFreePort();
            NetworkApplication app = BuildSecureServer(port);
            await app.ActivateAsync(TestContext.Current.CancellationToken);

            TcpSession tcp = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                ServerPublicKey = TestEnvironment.GetServerPublicKey(),
                AutoReconnectEnabled = true,
                ResumeEnabled = false,
                ReconnectMaxAttempts = maxAttempts,
                ReconnectBaseDelayMillis = 20,
                ReconnectMaxDelayMillis = 20,
            });
            await tcp.ConnectWithResumeAsync(ct: TestContext.Current.CancellationToken);
            return new CallbackScenario(tcp, () => tcp.ReconnectSupervisor.HandleTransportDisconnected(new NetworkException("drop")), app);
        }

        public async ValueTask DisposeAsync()
        {
            await this.Session.DisconnectAsync();
            this.Session.Dispose();
            if (server is not null)
            {
                await server.DeactivateAsync(TestContext.Current.CancellationToken);
                server.Dispose();
            }
        }
    }

    /// <summary>
    /// A transport whose every reconnect connects and resumes but drops again inside the resume
    /// callback, until <c>dropsBeforeStable</c> reconnects have dropped.
    /// </summary>
    private sealed class FlappingSession : TransportSession
    {
        private readonly int _dropsBeforeStable;
        private bool _connected;
        private int _drops;
        private EventHandler<IBufferLease>? _onMessage;
        private EventHandler<Exception>? _onDisconnected;

        public int ConnectCalls;

        public TaskCompletionSource<Task> ReadyDuringFirstReconnect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FlappingSession(int maxAttempts, int dropsBeforeStable)
        {
            _dropsBeforeStable = dropsBeforeStable;
            this.Options = new TransportOptions
            {
                AutoReconnectEnabled = true,
                ResumeEnabled = true,
                ReconnectMaxAttempts = maxAttempts,
                ReconnectBaseDelayMillis = 1,
                ReconnectMaxDelayMillis = 1,
            };

            this.OnResumedAsync = ct =>
            {
                _ = this.ReadyDuringFirstReconnect.TrySetResult(this.WaitUntilReadyAsync(CancellationToken.None));
                if (_drops++ < _dropsBeforeStable)
                {
                    this.RaiseDrop();
                }

                return Task.CompletedTask;
            };
        }

        public override TransportOptions Options { get; }

        public override bool IsConnected => Volatile.Read(ref _connected);

        public override event EventHandler? OnConnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnDisconnected
        {
            add => _onDisconnected += value;
            remove => _onDisconnected -= value;
        }

        public override event EventHandler<IBufferLease>? OnMessageReceived
        {
            add => _onMessage += value;
            remove => _onMessage -= value;
        }

        public override event EventHandler<Exception>? OnError
        {
            add { }
            remove { }
        }

        public void RaiseDrop()
        {
            Volatile.Write(ref _connected, false);
            _onDisconnected?.Invoke(this, new NetworkException("drop"));
        }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
        {
            _ = Interlocked.Increment(ref this.ConnectCalls);
            Volatile.Write(ref _connected, true);
            return Task.CompletedTask;
        }

        public override Task DisconnectAsync()
        {
            this.MarkIntentionalDisconnect();
            Volatile.Write(ref _connected, false);
            return Task.CompletedTask;
        }

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            if (packet is SessionResume { Stage: SessionResumeStage.REQUEST })
            {
                this.RespondToResume();
            }

            return Task.CompletedTask;
        }

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this.MarkIntentionalDisconnect();
            }
        }

        private void RespondToResume()
        {
            Bytes32 proof = ResumeProofs.Response(this.State.Secret, this.State.SessionToken, Clock.UnixSecondsNow() / 30);

            using SessionResume response = new();
            response.Initialize(SessionResumeStage.RESPONSE, this.State.SessionToken, ProtocolReason.NONE, proof);

            byte[] data = response.Serialize();
            using BufferLease lease = BufferLease.CopyFrom(data);
            _onMessage?.Invoke(this, lease);
        }
    }
}
