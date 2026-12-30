// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Codec.Serialization;
using Nalix.Environment.Configuration;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Network.Options;
using Nalix.Observability;
using Nalix.Observability.Contracts;
using Nalix.Observability.Tests.TestSupport;
using Nalix.Runtime.Dispatching;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Tests.Shared;

namespace Nalix.Observability.Tests.Integration;

/// <summary>
/// Real WebSocket integration test for the RuntimeObservation roundtrip.
/// Starts a full Nalix server in-process, connects through the SDK WebSocket
/// client path, completes the X25519 handshake, authenticates via
/// ObservabilityAccess, then sends RuntimeObservation and traces every
/// boundary from client send through server handler invocation and back.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class RuntimeObservationWebSocketIntegrationTests : IDisposable
{
    private readonly NetworkConfigSnapshot _configSnapshot = new();
    private const int TimeoutMs = 5_000;
    private readonly string _certificatePath;
    private readonly ITestOutputHelper _output;

    public RuntimeObservationWebSocketIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _certificatePath = Path.Combine(
            Path.GetTempPath(), $"nalix-obs-ws-{Guid.NewGuid():N}.private");
        this.WriteCertificate();
    }

    [Fact]
    public async Task RuntimeObservation_WithWebSocketEndToEnd_ReachesHandler()
    {
        BoundaryCounters counters = new();
        ushort port = GetFreePort();

        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Host = "127.0.0.1";

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();

        _ = builder.UseSecureConnections(_certificatePath);
        _ = builder.UseSystemControl();
        _ = builder.UseTimeSync();
        _ = builder.UseSessions();
        _ = builder.UseObservability();

        _ = builder.ConfigureDispatchOptions(options =>
        {
            _ = options.WithMiddleware(new EarlyBoundaryMiddleware(counters));
            _ = options.WithMiddleware(new BoundaryTrackingMiddleware(counters));
        });

        _ = builder.MapWebSocket<DefaultProtocol>()
               .OnPort(port)
               .WithPath("/ws/")
               .WithFactory(dispatch => new InstrumentedProtocol(dispatch, counters));

        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync();

        await Task.Delay(500);

        StringBuilder diagnostics = new(4096);

        try
        {
            TransportOptions transportOptions = new()
            {
                Address = "127.0.0.1",
                Port = port,
                CompressionEnabled = false,
                ConnectTimeoutMillis = TimeoutMs
            };

            WebSocketTransportOptions wsOptions = new() { Path = "/ws/" };

            using WebSocketSession client = new(transportOptions, wsOptions);

            await client.ConnectAsync();
            _ = Interlocked.Increment(ref counters.ClientWsConnected);

            Assert.True(client.IsConnected, "Client failed to connect via WebSocket.");

            using CancellationTokenSource handshakeCts = new(TimeoutMs);

            await client.HandshakeAsync(handshakeCts.Token);
            _ = Interlocked.Increment(ref counters.ClientHandshakeCompleted);

            Assert.True(client.State.EncryptionEnabled,
                "Handshake completed but encryption was not enabled on the client.");

            AppendComparisonInfo(diagnostics);

            Bytes32 adminKey = ObservabilityKey.Current;

            ObservabilityAccess accessRequest = PacketBase<ObservabilityAccess>.Create();
            accessRequest.Initialize(
                ObservabilityAccessStage.REQUEST,
                accessKey: adminKey);

            _ = diagnostics.AppendLine();
            _ = diagnostics.AppendLine("-- ObservabilityAccess --");
            _ = diagnostics.AppendLine($"  StaticOpCode     = 0x{ObservabilityAccess.StaticOpCode:X4}");
            _ = diagnostics.AppendLine($"  Stage            = {accessRequest.Stage}");
            _ = diagnostics.AppendLine($"  AccessKey.IsZero = {accessRequest.AccessKey.IsZero}");
            _ = diagnostics.AppendLine($"  Length           = {accessRequest.Length}");
            _ = diagnostics.AppendLine($"  Validate         = {accessRequest.Validate(out string? accessValReason)} ({accessValReason ?? "ok"})");

            _ = Interlocked.Increment(ref counters.ClientObsAccessSent);

            RequestOptions accessOpts = RequestOptions.Default
                .WithTimeout(TimeoutMs)
                .WithEncrypt();

            ObservabilityAccess accessResponse;
            try
            {
                accessResponse = await client.RequestAsync<ObservabilityAccess>(
                    accessRequest, accessOpts);
            }
            catch (Exception ex)
            {
                _ = diagnostics.AppendLine();
                _ = diagnostics.AppendLine($"-- DEBUG EXCEPTION on ObservabilityAccess: {ex.GetType().Name}: {ex.Message} --");
                AppendBoundaryReport(diagnostics, counters);
                Assert.Fail(diagnostics.ToString());
                return;
            }

            _ = Interlocked.Increment(ref counters.ClientObsAccessReceived);

            _ = diagnostics.AppendLine($"  Response.Stage       = {accessResponse.Stage}");
            _ = diagnostics.AppendLine($"  Response.Reason      = {accessResponse.Reason}");
            _ = diagnostics.AppendLine($"  Response.AccessLevel = {accessResponse.AccessLevel}");

            Assert.Equal(ObservabilityAccessStage.RESPONSE, accessResponse.Stage);
            Assert.Equal(ProtocolReason.NONE, accessResponse.Reason);
            Assert.Equal(PermissionLevel.OBSERVER, accessResponse.AccessLevel);

            RuntimeObservation runtimeRequest = PacketBase<RuntimeObservation>.Create();
            runtimeRequest.Initialize(
                RuntimeObservationStage.REQUEST,
                RuntimeObservationTargets.INSTANCES,
                ProtocolReason.NONE);

            _ = diagnostics.AppendLine();
            _ = diagnostics.AppendLine("-- RuntimeObservation (pre-send assertions) --");
            _ = diagnostics.AppendLine($"  StaticOpCode               = 0x{RuntimeObservation.StaticOpCode:X4}");
            _ = diagnostics.AppendLine($"  PacketSchema.StaticSize    = {PacketSchema<RuntimeObservation>.StaticSize}");
            _ = diagnostics.AppendLine($"  Formatter                  = {FormatterProvider.Get<RuntimeObservation>().GetType().FullName}");

            bool validateResult = runtimeRequest.Validate(out string? valReason);
            _ = diagnostics.AppendLine($"  Validate                   = {validateResult} ({valReason ?? "ok"})");
            _ = diagnostics.AppendLine($"  Stage                      = {runtimeRequest.Stage}");
            _ = diagnostics.AppendLine($"  Target                     = {runtimeRequest.Targets}");
            _ = diagnostics.AppendLine($"  Reason                     = {runtimeRequest.Reason}");
            _ = diagnostics.AppendLine($"  ObservationData.Length     = {runtimeRequest.ObservationData.Length}");
            _ = diagnostics.AppendLine($"  OpCode                     = 0x{runtimeRequest.OpCode:X4}");
            _ = diagnostics.AppendLine($"  Length                     = {runtimeRequest.Length}");

            Assert.True(validateResult, valReason);
            Assert.Equal(RuntimeObservationStage.REQUEST, runtimeRequest.Stage);
            Assert.NotEqual(RuntimeObservationTargets.NONE, runtimeRequest.Targets);
            Assert.Equal(0, runtimeRequest.ObservationData.Length);
            Assert.Equal(RuntimeObservation.StaticOpCode, runtimeRequest.OpCode);
            Assert.True(runtimeRequest.Length >= PacketSchema<RuntimeObservation>.StaticSize,
                $"packet.Length ({runtimeRequest.Length}) < StaticSize ({PacketSchema<RuntimeObservation>.StaticSize})");

            byte[] serialized = runtimeRequest.Serialize();
            _ = diagnostics.AppendLine($"  Serialized.Length           = {serialized.Length}");
            _ = diagnostics.AppendLine($"  Serialized[0..32]          = {FormatHex(serialized.AsSpan(0, Math.Min(32, serialized.Length)))}");

            _ = Interlocked.Increment(ref counters.ClientRuntimeObsSent);

            RequestOptions runtimeOpts = RequestOptions.Default
                .WithTimeout(TimeoutMs)
                .WithEncrypt();

            RuntimeObservation runtimeResponse;
            try
            {
                runtimeResponse = await client.RequestAsync<RuntimeObservation>(
                    runtimeRequest, runtimeOpts);
            }
            catch (TimeoutException tex)
            {
                _ = diagnostics.AppendLine();
                _ = diagnostics.AppendLine("-- TIMEOUT: RuntimeObservation response not received --");
                _ = diagnostics.AppendLine($"  Exception: {tex.Message}");
                AppendBoundaryReport(diagnostics, counters);

                string? firstFailing = DetermineFirstFailingBoundary(counters);
                Assert.Fail(
                    $"RuntimeObservation TIMEOUT.\n" +
                    $"First failing boundary: {firstFailing}\n\n" +
                    diagnostics.ToString());
                return;
            }
            catch (OperationCanceledException oce)
            {
                _ = diagnostics.AppendLine();
                _ = diagnostics.AppendLine("-- CANCELED: RuntimeObservation request canceled --");
                _ = diagnostics.AppendLine($"  Exception: {oce.Message}");
                AppendBoundaryReport(diagnostics, counters);

                string? firstFailing = DetermineFirstFailingBoundary(counters);
                Assert.Fail(
                    $"RuntimeObservation CANCELED.\n" +
                    $"First failing boundary: {firstFailing}\n\n" +
                    diagnostics.ToString());
                return;
            }
            catch (Exception ex)
            {
                _ = diagnostics.AppendLine();
                _ = diagnostics.AppendLine($"-- EXCEPTION: {ex.GetType().Name} --");
                _ = diagnostics.AppendLine(FormatExceptionChain(ex));
                AppendBoundaryReport(diagnostics, counters);

                string? firstFailing = DetermineFirstFailingBoundary(counters);
                Assert.Fail(
                    $"RuntimeObservation EXCEPTION.\n" +
                    $"First failing boundary: {firstFailing}\n\n" +
                    diagnostics.ToString());
                return;
            }

            _ = Interlocked.Increment(ref counters.ClientRuntimeObsReceived);

            _ = diagnostics.AppendLine();
            _ = diagnostics.AppendLine("-- RuntimeObservation response --");
            _ = diagnostics.AppendLine($"  Response.Stage               = {runtimeResponse.Stage}");
            _ = diagnostics.AppendLine($"  Response.Targets              = {runtimeResponse.Targets}");
            _ = diagnostics.AppendLine($"  Response.Reason              = {runtimeResponse.Reason}");
            _ = diagnostics.AppendLine($"  Response.ObservationData.Length = {runtimeResponse.ObservationData.Length}");
            _ = diagnostics.AppendLine($"  Response.OpCode              = 0x{runtimeResponse.OpCode:X4}");

            string? boundaryFailure = DetermineFirstFailingBoundary(counters);
            for (long deadline = System.Environment.TickCount64 + TimeoutMs;
                 boundaryFailure is not null && System.Environment.TickCount64 < deadline;
                 boundaryFailure = DetermineFirstFailingBoundary(counters))
            {
                await Task.Delay(10);
            }

            AppendBoundaryReport(diagnostics, counters);

            if (boundaryFailure is not null)
            {
                Assert.Fail(
                    $"RuntimeObservation response received but a boundary was not crossed.\n" +
                    $"First missing boundary: {boundaryFailure}\n\n" +
                    diagnostics.ToString());
            }

            Assert.Equal(RuntimeObservationStage.RESPONSE, runtimeResponse.Stage);
            Assert.True(runtimeResponse.Targets.HasFlag(RuntimeObservationTargets.INSTANCES),
                $"Response.Targets = {runtimeResponse.Targets} does not include INSTANCES.");
            Assert.True(runtimeResponse.SampledAt > 0, "Response.SampledAt was not stamped by the server.");
            using (System.Text.Json.JsonDocument payload = System.Text.Json.JsonDocument.Parse(runtimeResponse.ObservationData))
            {
                Assert.True(payload.RootElement.TryGetProperty(RuntimeObservationSections.Instances, out _),
                    "Response payload has no Instances section.");
            }

            Assert.True(
                Volatile.Read(ref counters.ServerHandlerInvoked_RuntimeObs) > 0,
                $"Server handler invocation count is 0.\n{diagnostics}");

            Assert.True(
                Volatile.Read(ref counters.ServerResponseSent_RuntimeObs) > 0,
                $"Server response-sent count is 0.\n{diagnostics}");

            _ = diagnostics.AppendLine();
            _ = diagnostics.AppendLine("-- ALL BOUNDARIES PASSED --");
            _ = diagnostics.AppendLine();
        }
        finally
        {
            await app.DeactivateAsync();
            _output.WriteLine(diagnostics.ToString());
        }
    }

    private sealed class InstrumentedProtocol : Nalix.Network.Protocols.Protocol
    {
        private readonly IPacketDispatch _dispatch;
        private readonly DefaultFrameProcessor _frameProcessor;
        private readonly BoundaryCounters _counters;
        private static readonly IOpCodeExtractor s_opCodeExtractor = new DefaultOpCodeExtractor();

        public override IFrameProcessor FrameProcessor => _frameProcessor;
        public override IOpCodeExtractor OpCodeExtractor => s_opCodeExtractor;

        public InstrumentedProtocol(IPacketDispatch dispatch, BoundaryCounters counters)
        {
            _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
            _counters = counters ?? throw new ArgumentNullException(nameof(counters));
            _frameProcessor = new DefaultFrameProcessor(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, this);
            this.IsAccepting = true;
            this.KeepConnectionOpen = true;
        }

        public override void ProcessMessage(object? sender, IConnectionEventArgs args)
        {
            if (args.Lease is null)
            {
                return;
            }

            ushort opcode = s_opCodeExtractor.Extract(args.Lease.Span);

            if (opcode == RuntimeObservation.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _counters.ServerFrameDecoded_RuntimeObs);
            }
            else if (opcode == ObservabilityAccess.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _counters.ServerFrameDecoded_ObsAccess);
            }

            _ = Interlocked.Increment(ref _counters.ServerTotalFramesDecoded);

            _dispatch.HandlePacket(args.Lease, args.Connection);
        }
    }

    [MiddlewareOrder(-200)]
    private sealed class EarlyBoundaryMiddleware : IPacketMiddleware<IPacket>
    {
        private readonly BoundaryCounters _c;
        public EarlyBoundaryMiddleware(BoundaryCounters c) => _c = c;

        public async ValueTask InvokeAsync(
            IPacketContext<IPacket> context,
            Func<CancellationToken, ValueTask> next)
        {
            ushort opcode = context.Packet.Header.OpCode;

            if (opcode == RuntimeObservation.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _c.ServerDispatchReached_RuntimeObs);
            }
            else if (opcode == ObservabilityAccess.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _c.ServerDispatchReached_ObsAccess);
            }

            await next(context.CancellationToken).ConfigureAwait(false);
        }
    }

    [MiddlewareOrder(100)]
    private sealed class BoundaryTrackingMiddleware : IPacketMiddleware<IPacket>
    {
        private readonly BoundaryCounters _c;

        public BoundaryTrackingMiddleware(BoundaryCounters c) => _c = c;

        public async ValueTask InvokeAsync(
            IPacketContext<IPacket> context,
            Func<CancellationToken, ValueTask> next)
        {
            ushort opcode = context.Packet.Header.OpCode;

            if (opcode == RuntimeObservation.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _c.ServerHandlerInvoked_RuntimeObs);
            }
            else if (opcode == ObservabilityAccess.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _c.ServerHandlerInvoked_ObsAccess);
            }

            await next(context.CancellationToken).ConfigureAwait(false);

            if (opcode == RuntimeObservation.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _c.ServerResponseSent_RuntimeObs);
            }
            else if (opcode == ObservabilityAccess.StaticOpCode)
            {
                _ = Interlocked.Increment(ref _c.ServerResponseSent_ObsAccess);
            }
        }
    }

    private sealed class BoundaryCounters
    {
        public int ServerTotalFramesDecoded;
        public int ServerFrameDecoded_ObsAccess;
        public int ServerFrameDecoded_RuntimeObs;

        public int ServerDispatchReached_ObsAccess;
        public int ServerDispatchReached_RuntimeObs;

        public int ServerHandlerInvoked_ObsAccess;
        public int ServerResponseSent_ObsAccess;
        public int ServerHandlerInvoked_RuntimeObs;
        public int ServerResponseSent_RuntimeObs;

        public int ClientWsConnected;
        public int ClientHandshakeCompleted;
        public int ClientObsAccessSent;
        public int ClientObsAccessReceived;
        public int ClientRuntimeObsSent;
        public int ClientRuntimeObsReceived;
    }

    private static string? DetermineFirstFailingBoundary(BoundaryCounters c)
    {
        if (Volatile.Read(ref c.ClientWsConnected) == 0)
            return "Client WebSocket connection";
        if (Volatile.Read(ref c.ClientHandshakeCompleted) == 0)
            return "Client X25519 handshake";
        if (Volatile.Read(ref c.ClientObsAccessSent) == 0)
            return "ObservabilityAccess client send";
        if (Volatile.Read(ref c.ServerFrameDecoded_ObsAccess) == 0)
            return "ObservabilityAccess frame not decoded by server";
        if (Volatile.Read(ref c.ServerDispatchReached_ObsAccess) == 0)
            return "ObservabilityAccess frame decoded but dropped before dispatch middleware";
        if (Volatile.Read(ref c.ServerHandlerInvoked_ObsAccess) == 0)
            return "ObservabilityAccess reached dispatch but permission/validation/handler-lookup failed";
        if (Volatile.Read(ref c.ServerResponseSent_ObsAccess) == 0)
            return "ObservabilityAccess server response send";
        if (Volatile.Read(ref c.ClientObsAccessReceived) == 0)
            return "ObservabilityAccess client response";
        if (Volatile.Read(ref c.ClientRuntimeObsSent) == 0)
            return "RuntimeObservation client send";
        if (Volatile.Read(ref c.ServerFrameDecoded_RuntimeObs) == 0)
            return "RuntimeObservation disappeared between client WebSocket write and server frame decode";
        if (Volatile.Read(ref c.ServerDispatchReached_RuntimeObs) == 0)
            return "RuntimeObservation frame decoded but dropped before dispatch middleware";
        if (Volatile.Read(ref c.ServerHandlerInvoked_RuntimeObs) == 0)
            return "RuntimeObservation reached dispatch but permission check, validation, or handler lookup failed";
        if (Volatile.Read(ref c.ServerResponseSent_RuntimeObs) == 0)
            return "RuntimeObservation handler ran but response was not sent or not received";
        if (Volatile.Read(ref c.ClientRuntimeObsReceived) == 0)
            return "RuntimeObservation handler ran but response was not received by client";
        return null;
    }

    private static void AppendBoundaryReport(StringBuilder sb, BoundaryCounters c)
    {
        _ = sb.AppendLine();
        _ = sb.AppendLine("-- Boundary Report --");
        _ = sb.AppendLine($"  ClientWsConnected                   = {Volatile.Read(ref c.ClientWsConnected)}");
        _ = sb.AppendLine($"  ClientHandshakeCompleted            = {Volatile.Read(ref c.ClientHandshakeCompleted)}");
        _ = sb.AppendLine($"  ClientObsAccessSent                 = {Volatile.Read(ref c.ClientObsAccessSent)}");
        _ = sb.AppendLine($"  ServerTotalFramesDecoded            = {Volatile.Read(ref c.ServerTotalFramesDecoded)}");
        _ = sb.AppendLine($"  ServerFrameDecoded_ObsAccess        = {Volatile.Read(ref c.ServerFrameDecoded_ObsAccess)}");
        _ = sb.AppendLine($"  ServerDispatchReached_ObsAccess     = {Volatile.Read(ref c.ServerDispatchReached_ObsAccess)}");
        _ = sb.AppendLine($"  ServerHandlerInvoked_ObsAccess      = {Volatile.Read(ref c.ServerHandlerInvoked_ObsAccess)}");
        _ = sb.AppendLine($"  ServerResponseSent_ObsAccess        = {Volatile.Read(ref c.ServerResponseSent_ObsAccess)}");
        _ = sb.AppendLine($"  ClientObsAccessReceived             = {Volatile.Read(ref c.ClientObsAccessReceived)}");
        _ = sb.AppendLine($"  ClientRuntimeObsSent                = {Volatile.Read(ref c.ClientRuntimeObsSent)}");
        _ = sb.AppendLine($"  ServerFrameDecoded_RuntimeObs       = {Volatile.Read(ref c.ServerFrameDecoded_RuntimeObs)}");
        _ = sb.AppendLine($"  ServerDispatchReached_RuntimeObs    = {Volatile.Read(ref c.ServerDispatchReached_RuntimeObs)}");
        _ = sb.AppendLine($"  ServerHandlerInvoked_RuntimeObs     = {Volatile.Read(ref c.ServerHandlerInvoked_RuntimeObs)}");
        _ = sb.AppendLine($"  ServerResponseSent_RuntimeObs       = {Volatile.Read(ref c.ServerResponseSent_RuntimeObs)}");
        _ = sb.AppendLine($"  ClientRuntimeObsReceived            = {Volatile.Read(ref c.ClientRuntimeObsReceived)}");

        string? first = DetermineFirstFailingBoundary(c);
        _ = sb.AppendLine($"  First failing boundary              = {first ?? "(none - all passed)"}");
    }

    private static void AppendComparisonInfo(StringBuilder sb)
    {
        _ = sb.AppendLine("-- Packet Type Comparison --");
        _ = sb.AppendLine($"  ObservabilityAccess.StaticOpCode              = 0x{ObservabilityAccess.StaticOpCode:X4}");
        _ = sb.AppendLine($"  RuntimeObservation.StaticOpCode               = 0x{RuntimeObservation.StaticOpCode:X4}");
        _ = sb.AppendLine($"  PacketSchema<ObservabilityAccess>.StaticSize  = {PacketSchema<ObservabilityAccess>.StaticSize}");
        _ = sb.AppendLine($"  PacketSchema<RuntimeObservation>.StaticSize   = {PacketSchema<RuntimeObservation>.StaticSize}");
        _ = sb.AppendLine($"  FormatterProvider.Get<ObservabilityAccess>()  = {FormatterProvider.Get<ObservabilityAccess>().GetType().FullName}");
        _ = sb.AppendLine($"  FormatterProvider.Get<RuntimeObservation>()   = {FormatterProvider.Get<RuntimeObservation>().GetType().FullName}");
    }

    private static ushort GetFreePort() => (ushort)TestPorts.Next();

    private void WriteCertificate()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_certificatePath)!);
        File.WriteAllText(_certificatePath,
            "0000000000000000000000000000000000000000000000000000000000000001");
    }

    private static string FormatHex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return "(empty)";
        StringBuilder sb = new(bytes.Length * 3);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i > 0) _ = sb.Append(' ');
            _ = sb.Append(bytes[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static string FormatExceptionChain(Exception? ex)
    {
        StringBuilder sb = new();
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            _ = sb.AppendLine($"[{cur.GetType().Name}] {cur.Message}");
        }
        return sb.ToString().TrimEnd();
    }

    public void Dispose()
    {
        _configSnapshot.Dispose();
        try
        {
            if (File.Exists(_certificatePath))
                File.Delete(_certificatePath);
        }
        catch
        {
        }

        TestInstances.Clear();
    }
}
