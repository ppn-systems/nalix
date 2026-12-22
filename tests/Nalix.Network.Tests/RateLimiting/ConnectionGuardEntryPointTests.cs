// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using FluentAssertions;
using Nalix.Environment.IO;
using Nalix.Network.Internal.Security;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;
using Nalix.Network.RateLimiting;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.RateLimiting;

/// <summary>
/// Compares what the <see cref="IPEndPoint"/> and <see cref="SocketEndpoint"/> entry points decide for the same client.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionGuardEntryPointTests : IDisposable
{
    private readonly ConfigurationOptionsScope<TrustedProxyOptions> _proxyScope = new();
    private readonly ConfigurationOptionsScope<ConnectionBlacklistStoreOptions> _blacklistScope = new();
    private readonly ConfigurationOptionsScope<ConnectionBanStoreOptions> _banStoreScope = new();
    private readonly string _proxyPath;
    private readonly string _blacklistPath;

    public ConnectionGuardEntryPointTests()
    {
        _proxyScope.Options.StoreFileName = $"trusted_proxies_entry_point_{Guid.NewGuid():N}.txt";
        _proxyScope.Options.MaxConnectionsPerTrustedProxy = 3;
        _blacklistScope.Options.StoreFileName = $"blacklist_entry_point_{Guid.NewGuid():N}.txt";
        _blacklistScope.Options.Enabled = true;

        // A disposed guard would otherwise save the bans made here for every later guard in the process to load.
        _banStoreScope.Options.Enabled = false;

        _ = Directory.CreateDirectory(Directories.ConfigurationDirectory);
        _proxyPath = Path.Combine(Directories.ConfigurationDirectory, _proxyScope.Options.StoreFileName);
        _blacklistPath = Path.Combine(Directories.ConfigurationDirectory, _blacklistScope.Options.StoreFileName);
        File.WriteAllText(_proxyPath, string.Empty);
        File.WriteAllText(_blacklistPath, string.Empty);
    }

    public void Dispose()
    {
        _proxyScope.Dispose();
        _blacklistScope.Dispose();
        _banStoreScope.Dispose();
        File.Delete(_proxyPath);
        File.Delete(_blacklistPath);
    }

    /// <summary>List entry, client address, and whether the entry matches through each lookup.</summary>
    public static TheoryData<string, string, bool, bool> Lookups => new()
    {
        { "198.51.100.7", "198.51.100.7", true, true },
        { "198.51.100.7", "::ffff:198.51.100.7", true, true },
        { "198.51.100.7", "198.51.100.8", false, false },
        { "198.51.100.0/24", "198.51.100.7", true, true },
        { "198.51.100.0/24", "::ffff:198.51.100.7", true, true },
        { "198.51.100.0/23", "198.51.102.7", false, false },
        { "0.0.0.0/0", "198.51.100.7", true, true },
        { "0.0.0.0/0", "::ffff:198.51.100.7", true, true },
        { "0.0.0.0/0", "2001:db8::1", false, false },
        { "::ffff:198.51.100.0/120", "198.51.100.7", true, true },
        { "::ffff:198.51.100.0/120", "::ffff:198.51.100.7", true, true },
        { "2001:db8::1", "2001:db8::1", true, true },
        { "2001:db8::/33", "2001:db8:7fff::1", true, true },
        { "2001:db8::/33", "2001:db8:8000::1", false, false },
        { "fe80::/10", "fe80::1%3", true, true },
        { "fe80::1", "fe80::1%3", true, true },
        { "::/0", "2001:db8::1", true, true },
        { "::/0", "198.51.100.7", false, false },

        // The one disagreement: IPNetwork.Contains matches an IPv4-mapped client against ::/0 as IPv6, while a
        // SocketEndpoint has already unmapped it to IPv4. (Narrower ranges that still cover ::ffff:0:0/96, such as
        // ::/64, are not listed: IPNetwork.Contains itself answers differently for them on .NET 10 and .NET 11.)
        { "::/0", "::ffff:198.51.100.7", true, false },
    };

    [Theory]
    [MemberData(nameof(Lookups))]
    public void IsBlacklisted_WithEachAddressForm_MatchesAsDocumented(string entry, string client, bool viaAddress, bool viaEndpoint)
    {
        File.WriteAllLines(_blacklistPath, [entry]);
        NetworkAccessList accessList = new(_proxyScope.Options);
        IPAddress address = IPAddress.Parse(client);

        accessList.IsBlacklisted(address).Should().Be(viaAddress);
        accessList.IsBlacklisted(SocketEndpoint.FromIpAddress(address)).Should().Be(viaEndpoint);
    }

    [Theory]
    [MemberData(nameof(Lookups))]
    public void IsTrustedProxy_WithEachAddressForm_MatchesAsDocumented(string entry, string client, bool viaAddress, bool viaEndpoint)
    {
        File.WriteAllLines(_proxyPath, [entry]);
        NetworkAccessList accessList = new(_proxyScope.Options);
        IPAddress address = IPAddress.Parse(client);

        accessList.IsTrustedProxy(address).Should().Be(viaAddress);
        accessList.IsTrustedProxy(SocketEndpoint.FromIpAddress(address)).Should().Be(viaEndpoint);
    }

    [Theory]
    [MemberData(nameof(Lookups))]
    public void TryAccept_WithBlacklistEntry_FollowsTheLookupOfItsOwnAddressForm(string entry, string client, bool viaAddress, bool viaEndpoint)
    {
        File.WriteAllLines(_blacklistPath, [entry]);
        using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10 });
        IPAddress address = IPAddress.Parse(client);

        guard.TryAccept(new IPEndPoint(address, 80)).Should().Be(!viaAddress);
        guard.TryAccept(SocketEndpoint.FromIpAddress(address)).Should().Be(!viaEndpoint);
    }

    [Theory]
    [MemberData(nameof(Lookups))]
    public void TryAccept_WithTrustedProxyEntry_FollowsTheLookupOfItsOwnAddressForm(string entry, string client, bool viaAddress, bool viaEndpoint)
    {
        File.WriteAllLines(_proxyPath, [entry]);
        IPAddress address = IPAddress.Parse(client);
        IPEndPoint endPoint = new(address, 80);
        SocketEndpoint socketEndpoint = SocketEndpoint.FromIpAddress(address);

        // A trusted proxy may hold three connections, any other client one.
        CountAccepted(guard => guard.TryAccept(endPoint)).Should().Be(viaAddress ? 3 : 1);
        CountAccepted(guard => guard.TryAccept(socketEndpoint)).Should().Be(viaEndpoint ? 3 : 1);

        static int CountAccepted(Func<ConnectionGuard, bool> accept)
        {
            using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 1, MaxConnectionsPerWindow = 100 });
            int accepted = 0;
            for (int i = 0; i < 5; i++)
            {
                accepted += accept(guard) ? 1 : 0;
            }

            return accepted;
        }
    }

    [Theory]
    [InlineData("198.51.100.7", "blacklisted")]
    [InlineData("2001:db8::7", "blacklisted")]
    [InlineData("203.0.113.7", "banned")]
    [InlineData("2001:db9::7", "banned")]
    [InlineData("203.0.113.8", "over-limit")]
    [InlineData("2001:db9::8", "over-limit")]
    [InlineData("203.0.113.9", "subnet-full")]
    [InlineData("2001:db9::9", "subnet-full")]
    public void TryAcceptSocketEndpoint_WhenRejecting_AllocatesNothing(string client, string reason)
    {
        const int Attempts = 500;

        File.WriteAllLines(_blacklistPath, ["198.51.100.0/24", "2001:db8::/32"]);
        File.WriteAllLines(_proxyPath, ["10.0.0.0/8", "fd00::/8"]);
        using ConnectionGuard guard = new(new ConnectionQuotaOptions
        {
            MaxConnectionsPerIpAddress = 1,
            MaxConnectionsPerWindow = reason == "banned" ? 5 : 100_000,
            MaxConnectionsPerSubnet = 1,
            MaxSubnetConnectionsPerWindow = 100_000
        });

        IPAddress address = IPAddress.Parse(client);
        SocketEndpoint endpoint = SocketEndpoint.FromIpAddress(address);
        if (reason == "banned")
        {
            guard.BanEndpoint(address, TimeSpan.FromHours(1));
        }
        else if (reason == "over-limit")
        {
            guard.TryAccept(endpoint).Should().BeTrue();
        }
        else if (reason == "subnet-full")
        {
            byte[] neighbour = address.GetAddressBytes();
            neighbour[^1] = 200;
            guard.TryAccept(SocketEndpoint.FromIpAddress(new IPAddress(neighbour))).Should().BeTrue();
        }

        // The first round grows the attempt queue to a capacity the measured round stays within.
        int accepted = RejectAll(guard, endpoint, 520);
        long before = GC.GetAllocatedBytesForCurrentThread();
        accepted += RejectAll(guard, endpoint, Attempts);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        accepted.Should().Be(0);
        allocated.Should().Be(0);

        static int RejectAll(ConnectionGuard guard, SocketEndpoint endpoint, int attempts)
        {
            int accepted = 0;
            for (int i = 0; i < attempts; i++)
            {
                accepted += guard.TryAccept(endpoint) ? 1 : 0;
            }

            return accepted;
        }
    }
}
