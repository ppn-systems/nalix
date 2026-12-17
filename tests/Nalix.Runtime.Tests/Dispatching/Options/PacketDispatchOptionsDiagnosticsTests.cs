// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching.Options;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PacketDispatchOptionsDiagnosticsTests
{
    private const string Tag = "RT.PacketDispatchOptions:";

    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenPacketValidationFails_LogsOpCodeInHex()
    {
        const ushort opCode = 0x0ABC;
        ConcurrentQueue<string> messages = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new LogObserver(messages));

        PacketDispatchOptions<InvalidPacket> options = new();
        PacketHandler<InvalidPacket> template = PacketHandlerFactory.CreateDescriptor<InvalidPacket>(
            static (_, _) => new ValueTask<object?>((object?)null));
        PacketHandler<InvalidPacket> descriptor = new(
            opCode, template.Metadata, null, template.MethodName, template.ReturnType, template.Invoker, template.ExpectedPacketType);

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new InvalidPacket(), connection, encryptedOnWire: false).AsTask();
        }
        finally
        {
            connection.Dispose();
        }

        Assert.Contains(messages, m => m.StartsWith("validation-failed opcode=0x0ABC ", StringComparison.Ordinal));
    }

    [Fact]
    public void RegisterHandler_WhenExpectedPacketTypeDiffers_LogsOpCodeInHex()
    {
        const ushort opCode = 0x0ABD;
        ConcurrentQueue<string> messages = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new LogObserver(messages));

        PacketDispatchOptions<TestPacket> options = new();
        PacketHandler<TestPacket> template = PacketHandlerFactory.CreateDescriptor(
            static (_, _) => new ValueTask<object?>((object?)null));

        ((IPacketHandlerBuilder<TestPacket>)options).RegisterHandler(
            opCode, template.Metadata, template.MethodName, null, template.ReturnType, typeof(InvalidPacket), template.Invoker);

        Assert.Contains($"type-map opcode=0x0ABD -> {nameof(InvalidPacket)}", messages);
    }

    private sealed class InvalidPacket : IPacket, IPacketValidatable
    {
        public int Length => 0;
        public PacketHeader Header { get; set; }
        public byte[] Serialize() => [];
        public int Serialize(Span<byte> buffer) => 0;

        public bool Validate([NotNullWhen(false)] out string? failureReason)
        {
            failureReason = "invalid";
            return false;
        }
    }

    private sealed class LogObserver(ConcurrentQueue<string> messages) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog log && log.Tag.StartsWith(Tag, StringComparison.Ordinal))
            {
                messages.Enqueue(log.Message);
            }
        }
    }
}
