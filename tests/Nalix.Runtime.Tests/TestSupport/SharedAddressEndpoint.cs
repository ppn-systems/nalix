// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;

namespace Nalix.Runtime.Tests.TestSupport;

/// <summary>An endpoint with value equality, so different connections can share one address (a NAT).</summary>
internal sealed class SharedAddressEndpoint(string address) : INetworkEndpoint, IEquatable<SharedAddressEndpoint>
{
    public string Address { get; } = address;

    public int Port => 40000;

    public bool HasPort => true;

    public bool IsIPv6 => false;

    public bool Equals(SharedAddressEndpoint? other) => other is not null && string.Equals(this.Address, other.Address, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is SharedAddressEndpoint other && this.Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(this.Address);
}
