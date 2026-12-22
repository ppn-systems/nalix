// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>
/// The symbols behind the handler policy, SDK usage and secret comparison rules (NALIX111 to NALIX117), resolved once per
/// compilation.
/// </summary>
internal sealed class PolicySymbols
{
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

    public static PolicySymbols Create(Compilation compilation) => new(compilation);
}
