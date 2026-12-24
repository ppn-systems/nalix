// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>
/// The symbols behind the handler policy, SDK usage and secret comparison rules (NALIX111 to NALIX117 and NALIX122),
/// resolved once per compilation.
/// </summary>
internal sealed class PolicySymbols
{
    private const string Extensions = "Nalix.SDK.Transport.Extensions.";

    private PolicySymbols(Compilation compilation)
    {
        this.PacketPermissionAttribute = compilation.GetTypeByMetadataName("Nalix.Abstractions.Networking.Packets.PacketPermissionAttribute");
        this.PacketRateLimitAttribute = compilation.GetTypeByMetadataName("Nalix.Abstractions.Networking.Packets.PacketRateLimitAttribute");
        this.PacketTimeoutAttribute = compilation.GetTypeByMetadataName("Nalix.Abstractions.Networking.Packets.PacketTimeoutAttribute");
        this.PacketIdempotentAttribute = compilation.GetTypeByMetadataName("Nalix.Abstractions.Networking.Packets.PacketIdempotentAttribute");
        this.RateLimitMiddleware = compilation.GetTypeByMetadataName("Nalix.Runtime.Middleware.Standard.RateLimitMiddleware");
        this.TimeoutMiddleware = compilation.GetTypeByMetadataName("Nalix.Runtime.Middleware.Standard.TimeoutMiddleware");
        this.TransportSessionSubscriptions = compilation.GetTypeByMetadataName("Nalix.SDK.Transport.Extensions.TransportSessionSubscriptions");
        this.SubscriptionExtensions = compilation.GetTypeByMetadataName("Nalix.SDK.Extensions.SubscriptionExtensions");
        this.MemoryExtensions = compilation.GetTypeByMetadataName("System.MemoryExtensions");
        this.Enumerable = compilation.GetTypeByMetadataName("System.Linq.Enumerable");
        this.TaskType = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
        this.GenericTaskType = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
        this.ValueTaskType = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask");
        this.GenericValueTaskType = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
        this.PeerWaits = ResolvePeerWaits(compilation);
    }

    public INamedTypeSymbol? PacketPermissionAttribute { get; }
    public INamedTypeSymbol? PacketRateLimitAttribute { get; }
    public INamedTypeSymbol? PacketTimeoutAttribute { get; }
    public INamedTypeSymbol? PacketIdempotentAttribute { get; }
    public INamedTypeSymbol? RateLimitMiddleware { get; }
    public INamedTypeSymbol? TimeoutMiddleware { get; }
    public INamedTypeSymbol? TransportSessionSubscriptions { get; }
    public INamedTypeSymbol? SubscriptionExtensions { get; }
    public INamedTypeSymbol? MemoryExtensions { get; }
    public INamedTypeSymbol? Enumerable { get; }
    public INamedTypeSymbol? TaskType { get; }
    public INamedTypeSymbol? GenericTaskType { get; }
    public INamedTypeSymbol? ValueTaskType { get; }
    public INamedTypeSymbol? GenericValueTaskType { get; }

    /// <summary>The SDK extension methods that complete only once the peer has answered, keyed by containing type and name.</summary>
    public ImmutableArray<(INamedTypeSymbol Type, string Method)> PeerWaits { get; }

    public static PolicySymbols Create(Compilation compilation) => new(compilation);

    private static ImmutableArray<(INamedTypeSymbol Type, string Method)> ResolvePeerWaits(Compilation compilation)
    {
        ImmutableArray<(INamedTypeSymbol, string)>.Builder waits = ImmutableArray.CreateBuilder<(INamedTypeSymbol, string)>();

        Add("RequestExtensions", "RequestAsync", "TryRequestAsync");
        Add("StreamExtensions", "CollectStreamAsync", "StreamIntoAsync");
        Add("HeaderStreamExtensions", "RequestWithStreamAsync");
        Add("PingExtensions", "PingAsync");
        Add("TimeSyncExtensions", "SyncTimeAsync");
        Add("HandshakeExtensions", "HandshakeAsync");
        Add("RekeyExtensions", "RekeyAsync");
        Add("CipherExtensions", "UpdateCipherAsync");
        Add("ResumeExtensions", "ResumeSessionAsync", "ConnectWithResumeAsync", "ConnectWithResumeDetailedAsync");
        Add("ControlExtensions", "AwaitPacketAsync", "AwaitControlAsync");

        return waits.ToImmutable();

        void Add(string typeName, params string[] methods)
        {
            if (compilation.GetTypeByMetadataName(Extensions + typeName) is not { } type)
            {
                return;
            }

            foreach (string method in methods)
            {
                waits.Add((type, method));
            }
        }
    }
}
