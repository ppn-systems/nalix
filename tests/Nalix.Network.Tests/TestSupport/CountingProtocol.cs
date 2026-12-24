// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Network.Protocols;

namespace Nalix.Network.Tests.TestSupport;

/// <summary>The figures of a protocol's report.</summary>
internal readonly record struct ProtocolCounts(ulong Messages, long Sent, ulong Errors)
{
    public static ProtocolCounts Read(Protocol protocol)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            protocol.WriteReportData(writer);
        }

        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        JsonElement root = document.RootElement;
        return new(
            root.GetProperty("TotalMessages").GetUInt64(),
            root.GetProperty("TotalMessagesSent").GetInt64(),
            root.GetProperty("TotalErrors").GetUInt64());
    }
}

/// <summary>A protocol whose own frame processor counts what it is given.</summary>
internal sealed class CountingProtocol : Protocol, IOpCodeExtractor
{
    private readonly Processor _processor;
    private readonly bool _inlinePostProcessing;
    private int _frames;

    public CountingProtocol(bool inlineProcessing = true, bool inlinePostProcessing = true)
    {
        _processor = new Processor(this, inlineProcessing);
        _inlinePostProcessing = inlinePostProcessing;
        this.IsAccepting = true;
        this.KeepConnectionOpen = true;
    }

    /// <summary>Runs inside the frame processor, after the frame was counted.</summary>
    public Action<IConnectionEventArgs>? OnFrame { get; set; }

    /// <summary>Runs inside post-processing.</summary>
    public Action? OnSent { get; set; }

    /// <summary>Runs while a connection is validated.</summary>
    public Action? OnValidate { get; set; }

    /// <summary>The frames the frame processor was given.</summary>
    public int Frames => Volatile.Read(ref _frames);

    /// <summary>The length of the last frame the processor was given.</summary>
    public int LastFrameLength { get; private set; }

    /// <summary>The server side of every connection, in accept order.</summary>
    public ConcurrentQueue<IConnection> Accepted { get; } = new();

    public override IFrameProcessor FrameProcessor => _processor;

    public override IOpCodeExtractor OpCodeExtractor => this;

    public override bool SupportsInlinePostProcessing => _inlinePostProcessing;

    public ushort Extract(ReadOnlySpan<byte> payload) => 0;

    public override void ProcessMessage(object? sender, IConnectionEventArgs args)
    {
    }

    public override void OnAccept(IConnection connection, CancellationToken cancellationToken = default)
    {
        // Fragments are accepted only from a connection that completed the handshake.
        connection.Level = PermissionLevel.ESTABLISHED;
        base.OnAccept(connection, cancellationToken);
        this.Accepted.Enqueue(connection);
    }

    protected override bool ValidateConnection(IConnection connection)
    {
        this.OnValidate?.Invoke();
        return true;
    }

    protected override void OnPostProcess(IConnectionEventArgs args) => this.OnSent?.Invoke();

    private sealed class Processor(CountingProtocol owner, bool inline) : IFrameProcessor
    {
        public bool SupportsInlineProcessing => inline;

        public void ProcessFrame(object? sender, IConnectionEventArgs args)
        {
            owner.LastFrameLength = args.Lease?.Length ?? -1;
            _ = Interlocked.Increment(ref owner._frames);
            owner.OnFrame?.Invoke(args);
        }
    }
}
