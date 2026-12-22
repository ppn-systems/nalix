// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using System.Reflection;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Network.Internal.Security;
using Nalix.Network.Options;
using Nalix.Network.RateLimiting;
using Nalix.Network.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.RateLimiting;

[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionGuardTests
{
    private static IPAddress GetUniqueIp()
    {
        byte[] b = Guid.NewGuid().ToByteArray();
        byte first = (byte)(b[0] % 223 + 1);
        if (first == 127)
        {
            first = 126; // loopback is exempt from quotas by default
        }

        return new IPAddress(new byte[] { first, b[1], b[2], b[3] });
    }

    private static (long Attempts, long Rejections) ReadAttemptCounters(ConnectionGuard guard)
    {
        using System.IO.MemoryStream stream = new();
        using (System.Text.Json.Utf8JsonWriter writer = new(stream))
        {
            guard.WriteReportData(writer);
        }

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stream.ToArray());
        long attempts = -1;
        long rejections = -1;
        foreach (System.Text.Json.JsonProperty property in EnumerateAll(doc.RootElement))
        {
            if (property.Name == "TotalAttempts")
            {
                attempts = property.Value.GetInt64();
            }
            else if (property.Name == "TotalRejections")
            {
                rejections = property.Value.GetInt64();
            }
        }

        return (attempts, rejections);

        static System.Collections.Generic.IEnumerable<System.Text.Json.JsonProperty> EnumerateAll(System.Text.Json.JsonElement element)
        {
            if (element.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                yield break;
            }

            foreach (System.Text.Json.JsonProperty property in element.EnumerateObject())
            {
                yield return property;
                foreach (System.Text.Json.JsonProperty nested in EnumerateAll(property.Value))
                {
                    yield return nested;
                }
            }
        }
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    public void TryAcceptSocketEndpoint_WhenProxySourceIsUnspecified_RejectsLikeTheIPEndPointOverload(string address)
    {
        using ConnectionGuard guard = new(new ConnectionQuotaOptions());
        IPEndPoint endpoint = new(IPAddress.Parse(address), 40000);

        guard.TryAccept(endpoint).Should().BeFalse();
        guard.TryAccept(Nalix.Network.Internal.Transport.SocketEndpoint.FromEndPoint(endpoint)).Should().BeFalse(
            "an unspecified source address is not a client and must not share one quota bucket");
    }

    [Theory]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("::ffff:0:0")]
    public void TryAccept_WhenSourceIsIPv4MappedUnspecified_RejectsLikeThePlainUnspecifiedAddress(string address)
    {
        using ConnectionGuard guard = new(new ConnectionQuotaOptions());
        IPEndPoint endpoint = new(IPAddress.Parse(address), 40000);

        // A dual-stack peer or a forwarded header can carry 0.0.0.0 in its IPv4-mapped form; it is still no client.
        guard.TryAccept(endpoint).Should().BeFalse();
        guard.TryAccept(Nalix.Network.Internal.Transport.SocketEndpoint.FromEndPoint(endpoint)).Should().BeFalse();
    }

    [Fact]
    public void TryAcceptSocketEndpoint_WhenEndpointIsEmpty_CountsTheAttemptItRejects()
    {
        using ConnectionGuard guard = new(new ConnectionQuotaOptions());

        guard.TryAccept(Nalix.Network.Internal.Transport.SocketEndpoint.Empty).Should().BeFalse();

        (long attempts, long rejections) = ReadAttemptCounters(guard);
        rejections.Should().Be(1);
        attempts.Should().Be(1, "a rejected attempt is still an attempt, so the rejection rate stays at or below 100%");
    }

    [Fact]
    public void TryAccept_WhenUnderLimit_ReturnsTrue()
    {
        ConnectionQuotaOptions options = new() { MaxConnectionsPerIpAddress = 2 };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(GetUniqueIp(), 12345);

        guard.TryAccept(endpoint).Should().BeTrue();
        guard.TryAccept(endpoint).Should().BeTrue();
    }

    [Fact]
    public void TryAccept_WhenOverLimit_ReturnsFalse()
    {
        ConnectionQuotaOptions options = new() { MaxConnectionsPerIpAddress = 1 };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(GetUniqueIp(), 12345);

        guard.TryAccept(endpoint).Should().BeTrue();
        guard.TryAccept(endpoint).Should().BeFalse();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.12.34.56")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void TryAccept_LoopbackByDefault_IsNotThrottledOrBanned(string address)
    {
        ConnectionQuotaOptions options = new()
        {
            MaxConnectionsPerIpAddress = 2,
            MaxConnectionsPerWindow = 2,
            MaxConnectionsPerSubnet = 2,
            MaxSubnetConnectionsPerWindow = 2,
        };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(IPAddress.Parse(address), 12345);

        for (int i = 0; i < 64; i++)
        {
            guard.TryAccept(endpoint).Should().BeTrue($"loopback connection #{i} must not be rejected");
        }
    }

    [Fact]
    public void TryAccept_LoopbackWithExemptionDisabled_IsLimited()
    {
        ConnectionQuotaOptions options = new() { MaxConnectionsPerIpAddress = 1, ExemptLoopback = false };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(IPAddress.Parse("127.0.0.77"), 12345);

        guard.TryAccept(endpoint).Should().BeTrue();
        guard.TryAccept(endpoint).Should().BeFalse();
    }

    [Fact]
    public void TryAccept_RemoteIp_StillLimitedWhileLoopbackExempt()
    {
        ConnectionQuotaOptions options = new() { MaxConnectionsPerIpAddress = 1 };
        using ConnectionGuard guard = new(options);
        IPEndPoint remote = new(GetUniqueIp(), 12345);

        guard.TryAccept(remote).Should().BeTrue();
        guard.TryAccept(remote).Should().BeFalse();
    }

    [Fact]
    public void OnConnectionClosed_AfterLimitReached_AllowsNewConnection()
    {
        ConnectionQuotaOptions options = new() { MaxConnectionsPerIpAddress = 1 };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(GetUniqueIp(), 12345);

        guard.TryAccept(endpoint).Should().BeTrue();
        guard.TryAccept(endpoint).Should().BeFalse();

        // Simulate connection closed
        IConnectionEventArgs args = Substitute.For<IConnectionEventArgs>();
        args.Connection.NetworkEndpoint.Address.Returns(endpoint.Address.ToString());
        args.Connection.NetworkEndpoint.Returns(Nalix.Network.Internal.Transport.SocketEndpoint.FromIpAddress(endpoint.Address));

        guard.OnConnectionClosed(null, args);

        guard.TryAccept(endpoint).Should().BeTrue();
    }

    [Fact]
    public void TryAccept_WhenBurstTooHigh_BansEndpoint()
    {
        using ConfigurationOptionsScope<ConnectionGuardOptions> guardOptionsScope = new();
        guardOptionsScope.Options.BanDuration = TimeSpan.FromSeconds(10);
        ConnectionQuotaOptions options = new()
        {
            MaxConnectionsPerWindow = 2,
            ConnectionRateWindow = TimeSpan.FromSeconds(10)
        };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(GetUniqueIp(), 12345);

        // Burst 2 connections
        guard.TryAccept(endpoint).Should().BeTrue();
        guard.TryAccept(endpoint).Should().BeTrue();

        // 3rd connection in window should trigger ban
        guard.TryAccept(endpoint).Should().BeFalse();

        // Even if we release one, it should still be banned
        IConnectionEventArgs args = Substitute.For<IConnectionEventArgs>();
        args.Connection.NetworkEndpoint.Returns(Nalix.Network.Internal.Transport.SocketEndpoint.FromIpAddress(endpoint.Address));
        guard.OnConnectionClosed(null, args);

        guard.TryAccept(endpoint).Should().BeFalse();
    }

    [Fact]
    public void TryAccept_WhenConcurrentLimitReachedAndSpamming_BansEndpoint()
    {
        using ConfigurationOptionsScope<ConnectionGuardOptions> guardOptionsScope = new();
        guardOptionsScope.Options.BanDuration = TimeSpan.FromSeconds(10);
        ConnectionQuotaOptions options = new()
        {
            MaxConnectionsPerIpAddress = 1,
            MaxConnectionsPerWindow = 2,
            ConnectionRateWindow = TimeSpan.FromSeconds(10)
        };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(GetUniqueIp(), 12345);

        // 1st attempt: Allowed (Current = 1, Limit = 1)
        guard.TryAccept(endpoint).Should().BeTrue();

        // 2nd attempt: Rejected due to concurrent limit (Current = 1, Limit = 1), but enqueued
        guard.TryAccept(endpoint).Should().BeFalse();

        // 3rd attempt: Exceeds rate limit (MaxConnectionsPerWindow = 2), triggers ban
        guard.TryAccept(endpoint).Should().BeFalse();

        // Release the 1st connection
        IConnectionEventArgs args = Substitute.For<IConnectionEventArgs>();
        args.Connection.NetworkEndpoint.Returns(Nalix.Network.Internal.Transport.SocketEndpoint.FromIpAddress(endpoint.Address));
        guard.OnConnectionClosed(null, args);

        // Even though concurrent limit is now 0, the IP should be banned
        guard.TryAccept(endpoint).Should().BeFalse();
    }

    [Fact]
    public void TryAccept_WhenSpammingWhileBanned_EscalatesBanDuration()
    {
        ConnectionQuotaOptions options = new()
        {
            MaxConnectionsPerIpAddress = 10,
            MaxConnectionsPerWindow = 2,
            ConnectionRateWindow = TimeSpan.FromSeconds(5)
        };
        using ConnectionGuard guard = new(options);
        IPEndPoint endpoint = new(GetUniqueIp(), 12345);

        // 1st & 2nd attempts: Allowed (within limit of 2)
        guard.TryAccept(endpoint).Should().BeTrue();
        guard.TryAccept(endpoint).Should().BeTrue();

        // 3rd attempt: Violates rate limit, triggers 1st ban (Tier 1: 1 minute)
        guard.TryAccept(endpoint).Should().BeFalse();

        // Use Reflection to retrieve the internal ConnectionLimitEntry to verify state
        System.Reflection.FieldInfo? mapField = typeof(ConnectionGuard).GetField("_map", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        System.Collections.Concurrent.ConcurrentDictionary<Nalix.Network.Internal.Transport.SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = (System.Collections.Concurrent.ConcurrentDictionary<Nalix.Network.Internal.Transport.SocketEndpoint, ConnectionGuard.ConnectionLimitEntry>) mapField!.GetValue(guard)!;
        Nalix.Network.Internal.Transport.SocketEndpoint key = Nalix.Network.Internal.Transport.SocketEndpoint.FromIpAddress(endpoint.Address);
        
        map.TryGetValue(key, out ConnectionGuard.ConnectionLimitEntry? entry).Should().BeTrue();
        entry!.BanCount.Should().Be(1);
        long initialBannedUntil = entry.BannedUntilTicks;

        // Simulate continuing to spam while banned.
        // We make more attempts to trigger rate limits while already banned.
        // To bypass the window throttling (which limits escalation to once per window),
        // we manually adjust LastBanTimeTicks backward to simulate elapsed window time.
        entry!.LastBanTimeTicks -= TimeSpan.FromSeconds(6).Ticks;

        guard.TryAccept(endpoint).Should().BeFalse();

        // Check if ban count escalated to 2 (Tier 2: 5 minutes) and BannedUntilTicks is extended
        entry.BanCount.Should().Be(2);
        entry.BannedUntilTicks.Should().BeGreaterThan(initialBannedUntil);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryAccept_WhenSpammingDuringLongerManualBan_KeepsTheManualBan(bool viaSocketEndpoint)
    {
        ConnectionQuotaOptions options = new()
        {
            MaxConnectionsPerIpAddress = 10,
            MaxConnectionsPerWindow = 2,
            ConnectionRateWindow = TimeSpan.FromSeconds(5)
        };
        using ConnectionGuard guard = new(options);
        IPAddress address = GetUniqueIp();
        IPEndPoint endpoint = new(address, 12345);
        Nalix.Network.Internal.Transport.SocketEndpoint key = Nalix.Network.Internal.Transport.SocketEndpoint.FromIpAddress(address);

        guard.BanEndpoint(address, TimeSpan.FromDays(30));

        System.Reflection.FieldInfo? mapField = typeof(ConnectionGuard).GetField("_map", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        System.Collections.Concurrent.ConcurrentDictionary<Nalix.Network.Internal.Transport.SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = (System.Collections.Concurrent.ConcurrentDictionary<Nalix.Network.Internal.Transport.SocketEndpoint, ConnectionGuard.ConnectionLimitEntry>)mapField!.GetValue(guard)!;
        map.TryGetValue(key, out ConnectionGuard.ConnectionLimitEntry? entry).Should().BeTrue();
        long manualBannedUntil = entry!.BannedUntilTicks;

        // Move the manual ban outside the escalation throttle window so spamming escalates the tier.
        entry.LastBanTimeTicks -= TimeSpan.FromSeconds(6).Ticks;

        for (int i = 0; i < 3; i++)
        {
            bool accepted = viaSocketEndpoint ? guard.TryAccept(key) : guard.TryAccept(endpoint);
            accepted.Should().BeFalse();
        }

        entry.BanCount.Should().Be(1, "spamming during the ban escalates the progressive tier");
        entry.BannedUntilTicks.Should().BeGreaterThanOrEqualTo(manualBannedUntil,
            "escalating to the 1 minute tier must not shorten the 30 day ban already in force");
    }

    [Fact]
    public void BanEndpoint_WithZeroDurationAfterPersistedBan_DoesNotRestoreBanAfterRestart()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        storeScope.Options.Enabled = true;
        storeScope.Options.StoreFileName = $"bans_guard_lift_{Guid.NewGuid():N}.bin";
        string path = System.IO.Path.Combine(Nalix.Environment.IO.Directories.DataDirectory, storeScope.Options.StoreFileName);

        ConnectionQuotaOptions options = new() { MaxConnectionsPerIpAddress = 10 };
        IPAddress address = GetUniqueIp();
        IPEndPoint endpoint = new(address, 12345);

        try
        {
            using (ConnectionGuard guard = new(options))
            {
                guard.BanEndpoint(address, TimeSpan.FromHours(24));
            }

            using (ConnectionGuard guard = new(options))
            {
                guard.TryAccept(endpoint).Should().BeFalse("the 24 hour ban was persisted");
                guard.BanEndpoint(address, TimeSpan.Zero);
                guard.TryAccept(endpoint).Should().BeTrue("the ban was lifted");
            }

            using (ConnectionGuard guard = new(options))
            {
                guard.TryAccept(endpoint).Should().BeTrue("a lifted ban must stay lifted after a restart");
            }
        }
        finally
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
    }

    [Fact]
    public void BanEndpoint_WithMaxDuration_BansTheEndpoint()
    {
        ConnectionQuotaOptions options = new() { MaxConnectionsPerIpAddress = 10 };
        using ConnectionGuard guard = new(options);
        IPAddress address = GetUniqueIp();
        IPEndPoint endpoint = new(address, 12345);

        guard.BanEndpoint(address, TimeSpan.MaxValue);

        guard.TryAccept(endpoint).Should().BeFalse("a TimeSpan.MaxValue ban is effectively permanent and must not overflow into the past");
    }

    [Fact]
    public void IsBannedOrBlacklisted_WhenBanned_ReturnsTrueWithoutRecordingAnAttempt()
    {
        using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10 });
        IPAddress address = GetUniqueIp();
        guard.BanEndpoint(address, TimeSpan.FromHours(1));
        (long attemptsBefore, long rejectionsBefore) = ReadAttemptCounters(guard);

        guard.IsBannedOrBlacklisted(address).Should().BeTrue();

        ReadAttemptCounters(guard).Should().Be((attemptsBefore, rejectionsBefore), "the check must not count as a connection attempt");
    }

    [Fact]
    public void IsBannedOrBlacklisted_AfterBanLifted_ReturnsFalse()
    {
        using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10 });
        IPAddress address = GetUniqueIp();
        guard.BanEndpoint(address, TimeSpan.FromHours(1));
        guard.BanEndpoint(address, TimeSpan.Zero);

        guard.IsBannedOrBlacklisted(address).Should().BeFalse();
    }

    [Fact]
    public void IsBannedOrBlacklisted_ForExemptLoopbackWithBan_ReturnsFalseLikeTryAccept()
    {
        using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10, ExemptLoopback = true });
        IPAddress address = IPAddress.Parse("127.0.0.42");
        guard.BanEndpoint(address, TimeSpan.FromHours(1));

        guard.IsBannedOrBlacklisted(address).Should().BeFalse();
        guard.TryAccept(new IPEndPoint(address, 12345)).Should().BeTrue("an exempt loopback address is not held to bans");
    }

    [Fact]
    public void TryAccept_WhenIpBlacklistedInFile_ReturnsFalse()
    {
        using ConfigurationOptionsScope<ConnectionBlacklistStoreOptions> blacklistScope = new();
        ConnectionBlacklistStoreOptions blacklistOptions = blacklistScope.Options;
        blacklistOptions.Enabled = true;
        blacklistOptions.StoreFileName = $"blacklist_test_{Guid.NewGuid():N}.txt";
        blacklistOptions.MaxBlacklistedIps = 10;

        string path = System.IO.Path.Combine(Nalix.Environment.IO.Directories.ConfigurationDirectory, blacklistOptions.StoreFileName);
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
        {
            System.IO.Directory.CreateDirectory(dir);
        }

        System.IO.File.WriteAllLines(path, new[]
        {
            "# Test Blacklist",
            "1.2.3.4",
            "   ",
            "# Another Comment",
            "5.6.7.8"
        });

        try
        {
            ConnectionQuotaOptions quotaOptions = new() { MaxConnectionsPerIpAddress = 10 };
            using ConnectionGuard guard = new(quotaOptions);

            IPEndPoint allowedEndpoint = new(IPAddress.Parse("10.0.0.1"), 80);
            IPEndPoint blacklistedEndpoint1 = new(IPAddress.Parse("1.2.3.4"), 80);
            IPEndPoint blacklistedEndpoint2 = new(IPAddress.Parse("5.6.7.8"), 80);

            guard.TryAccept(allowedEndpoint).Should().BeTrue();
            guard.TryAccept(blacklistedEndpoint1).Should().BeFalse();
            guard.TryAccept(blacklistedEndpoint2).Should().BeFalse();
        }
        finally
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
    }

    [Fact]
    public void TryAccept_AfterBlacklistFileIsDeleted_AcceptsTheIpAgain()
    {
        using ConfigurationOptionsScope<ConnectionBlacklistStoreOptions> blacklistScope = new();
        ConnectionBlacklistStoreOptions blacklistOptions = blacklistScope.Options;
        blacklistOptions.Enabled = true;
        blacklistOptions.StoreFileName = $"blacklist_delete_test_{Guid.NewGuid():N}.txt";
        blacklistOptions.MaxBlacklistedIps = 10;

        using ConfigurationOptionsScope<TrustedProxyOptions> proxyScope = new();
        proxyScope.Options.StoreFileName = $"trusted_proxies_delete_test_{Guid.NewGuid():N}.txt";

        string directory = Nalix.Environment.IO.Directories.ConfigurationDirectory;
        string blacklistPath = System.IO.Path.Combine(directory, blacklistOptions.StoreFileName);
        string proxiesPath = System.IO.Path.Combine(directory, proxyScope.Options.StoreFileName);
        _ = System.IO.Directory.CreateDirectory(directory);

        // The proxies file is older than the blacklist, so the blacklist holds the newest write time.
        System.IO.File.WriteAllText(proxiesPath, "# none\n");
        System.IO.File.SetLastWriteTimeUtc(proxiesPath, DateTime.UtcNow.AddHours(-1));
        System.IO.File.WriteAllLines(blacklistPath, new[] { "203.0.113.9" });

        FieldInfo reloaderField = typeof(ConnectionGuard).GetField("_accessListReloader", BindingFlags.Instance | BindingFlags.NonPublic)!;
        IPEndPoint endpoint = new(IPAddress.Parse("203.0.113.9"), 80);

        try
        {
            using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10 });
            ((AccessListReloader)reloaderField.GetValue(guard)!).CheckFileChanges();
            guard.TryAccept(endpoint).Should().BeFalse();

            // Removing the blacklist file unblocks the address on the next check, though no file got a newer write time.
            System.IO.File.Delete(blacklistPath);
            ((AccessListReloader)reloaderField.GetValue(guard)!).CheckFileChanges();

            guard.TryAccept(endpoint).Should().BeTrue();
        }
        finally
        {
            foreach (string path in new[] { blacklistPath, proxiesPath })
            {
                if (System.IO.File.Exists(path))
                {
                    System.IO.File.Delete(path);
                }
            }
        }
    }

    [Fact]
    public void TryAccept_WhenIpInBlacklistedCidr_ReturnsFalse()
    {
        using ConfigurationOptionsScope<ConnectionBlacklistStoreOptions> blacklistScope = new();
        ConnectionBlacklistStoreOptions blacklistOptions = blacklistScope.Options;
        blacklistOptions.Enabled = true;
        blacklistOptions.StoreFileName = $"blacklist_cidr_test_{Guid.NewGuid():N}.txt";
        blacklistOptions.MaxBlacklistedIps = 10;

        string path = System.IO.Path.Combine(Nalix.Environment.IO.Directories.ConfigurationDirectory, blacklistOptions.StoreFileName);
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
        {
            System.IO.Directory.CreateDirectory(dir);
        }

        System.IO.File.WriteAllLines(path, new[]
        {
            "# Test Blacklist CIDR",
            "192.168.1.0/24",
            "2001:db8::/32"
        });

        try
        {
            ConnectionQuotaOptions quotaOptions = new() { MaxConnectionsPerIpAddress = 10 };
            using ConnectionGuard guard = new(quotaOptions);

            IPEndPoint allowedEndpoint = new(IPAddress.Parse("192.168.2.1"), 80);
            IPEndPoint blacklistedEndpoint1 = new(IPAddress.Parse("192.168.1.5"), 80);
            IPEndPoint blacklistedEndpoint2 = new(IPAddress.Parse("192.168.1.99"), 80);
            IPEndPoint blacklistedIpv6Endpoint = new(IPAddress.Parse("2001:db8::1"), 80);

            guard.TryAccept(allowedEndpoint).Should().BeTrue();
            guard.TryAccept(blacklistedEndpoint1).Should().BeFalse();
            guard.TryAccept(blacklistedEndpoint2).Should().BeFalse();
            guard.TryAccept(blacklistedIpv6Endpoint).Should().BeFalse();
        }
        finally
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
    }

    [Fact]
    public void TryAccept_WhenIpInTrustedProxiesFile_BypassesStandardCeilings()
    {
        using ConfigurationOptionsScope<TrustedProxyOptions> proxyScope = new();
        TrustedProxyOptions proxyOptions = proxyScope.Options;
        proxyOptions.StoreFileName = $"trusted_proxies_test_{Guid.NewGuid():N}.txt";
        proxyOptions.MaxTrustedProxies = 10;
        proxyOptions.MaxConnectionsPerTrustedProxy = 3;

        string path = System.IO.Path.Combine(Nalix.Environment.IO.Directories.ConfigurationDirectory, proxyOptions.StoreFileName);
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
        {
            System.IO.Directory.CreateDirectory(dir);
        }

        System.IO.File.WriteAllLines(path, new[]
        {
            "# Test Trusted Proxies",
            "10.0.0.0/24",
            "192.168.100.5"
        });

        try
        {
            ConnectionQuotaOptions quotaOptions = new()
            {
                MaxConnectionsPerIpAddress = 1,
                MaxConnectionsPerWindow = 100
            };
            using ConnectionGuard guard = new(quotaOptions);

            IPEndPoint normalEndpoint = new(IPAddress.Parse("1.2.3.4"), 80);
            IPEndPoint trustedSubnetEndpoint = new(IPAddress.Parse("10.0.0.50"), 80);
            IPEndPoint trustedIpEndpoint = new(IPAddress.Parse("192.168.100.5"), 80);

            // Normal endpoint: limit is 1
            guard.TryAccept(normalEndpoint).Should().BeTrue();
            guard.TryAccept(normalEndpoint).Should().BeFalse();

            // Trusted subnet endpoint: limit is 3 (MaxConnectionsPerTrustedProxy)
            guard.TryAccept(trustedSubnetEndpoint).Should().BeTrue();
            guard.TryAccept(trustedSubnetEndpoint).Should().BeTrue();
            guard.TryAccept(trustedSubnetEndpoint).Should().BeTrue();
            guard.TryAccept(trustedSubnetEndpoint).Should().BeFalse();

            // Trusted specific IP endpoint: limit is 3 (MaxConnectionsPerTrustedProxy)
            guard.TryAccept(trustedIpEndpoint).Should().BeTrue();
            guard.TryAccept(trustedIpEndpoint).Should().BeTrue();
            guard.TryAccept(trustedIpEndpoint).Should().BeTrue();
            guard.TryAccept(trustedIpEndpoint).Should().BeFalse();
        }
        finally
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
    }

    [Fact]
    public void TryAccept_WhenTrustedProxyExceedsSubnetLimits_UsesTrustedProxyCeiling()
    {
        using ConfigurationOptionsScope<TrustedProxyOptions> proxyScope = new();
        TrustedProxyOptions proxyOptions = proxyScope.Options;
        proxyOptions.StoreFileName = $"trusted_proxies_test_{Guid.NewGuid():N}.txt";
        proxyOptions.MaxTrustedProxies = 10;
        proxyOptions.MaxConnectionsPerTrustedProxy = 20;
        proxyOptions.MaxAttemptsPerTrustedProxyWindow = 1000;

        string path = System.IO.Path.Combine(Nalix.Environment.IO.Directories.ConfigurationDirectory, proxyOptions.StoreFileName);
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
        {
            System.IO.Directory.CreateDirectory(dir);
        }

        System.IO.File.WriteAllLines(path, new[] { "192.168.77.5" });

        try
        {
            ConnectionQuotaOptions quotaOptions = new()
            {
                MaxConnectionsPerSubnet = 2,
                MaxSubnetConnectionsPerWindow = 3,
                ConnectionRateWindow = TimeSpan.FromMinutes(10)
            };
            using ConnectionGuard guard = new(quotaOptions);

            IPEndPoint trustedProxy = new(IPAddress.Parse("192.168.77.5"), 443);
            IPEndPoint neighbour = new(IPAddress.Parse("192.168.77.6"), 443);

            // A trusted proxy carries many clients; its ceiling is MaxConnectionsPerTrustedProxy (20),
            // not the /24 subnet quota (2 concurrent, 3 per window) meant for ordinary peers.
            for (int i = 0; i < 20; i++)
            {
                guard.TryAccept(trustedProxy).Should().BeTrue($"connection {i + 1} is within MaxConnectionsPerTrustedProxy");
            }

            guard.TryAccept(trustedProxy).Should().BeFalse("the 21st connection exceeds MaxConnectionsPerTrustedProxy");

            // The proxy's connections must not use up the subnet quota of an ordinary neighbour...
            guard.TryAccept(neighbour).Should().BeTrue();

            // ...and closing them must not free subnet slots the neighbour holds.
            for (int i = 0; i < 20; i++)
            {
                guard.Release(trustedProxy);
            }

            IPEndPoint secondNeighbour = new(IPAddress.Parse("192.168.77.7"), 443);
            guard.TryAccept(secondNeighbour).Should().BeTrue();
            guard.TryAccept(new IPEndPoint(IPAddress.Parse("192.168.77.8"), 443))
                 .Should().BeFalse("two ordinary peers already hold the subnet's MaxConnectionsPerSubnet = 2");
        }
        finally
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
    }

    [Fact]
    public void Release_WhenPeerBecomesTrustedProxyWhileConnected_FreesTheSubnetSlotsItTook()
    {
        using ConfigurationOptionsScope<TrustedProxyOptions> proxyScope = new();
        TrustedProxyOptions proxyOptions = proxyScope.Options;
        proxyOptions.StoreFileName = $"trusted_proxies_test_{Guid.NewGuid():N}.txt";
        proxyOptions.MaxTrustedProxies = 10;
        proxyOptions.MaxConnectionsPerTrustedProxy = 20;
        proxyOptions.MaxAttemptsPerTrustedProxyWindow = 1000;

        string path = WriteTrustedProxies(proxyOptions.StoreFileName, "10.0.0.1");
        try
        {
            ConnectionQuotaOptions quotaOptions = new()
            {
                MaxConnectionsPerSubnet = 2,
                MaxSubnetConnectionsPerWindow = 100,
                ConnectionRateWindow = TimeSpan.FromMinutes(10)
            };
            using ConnectionGuard guard = new(quotaOptions);

            IPEndPoint peer = new(IPAddress.Parse("192.168.78.5"), 443);
            guard.TryAccept(peer).Should().BeTrue();
            guard.TryAccept(peer).Should().BeTrue();

            // The operator adds the peer to the trusted proxy list while both connections are still open.
            _ = WriteTrustedProxies(proxyOptions.StoreFileName, "10.0.0.1", "192.168.78.5");
            ReloadAccessList(guard);

            guard.Release(peer);
            guard.Release(peer);

            // Both connections took a subnet slot when accepted, so closing them must give both back.
            guard.TryAccept(new IPEndPoint(IPAddress.Parse("192.168.78.6"), 443))
                 .Should().BeTrue("the peer's connections are closed, so the /24 holds no connections");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Release_WhenTrustedProxyIsRemovedWhileConnected_DoesNotFreeNeighbourSubnetSlots()
    {
        using ConfigurationOptionsScope<TrustedProxyOptions> proxyScope = new();
        TrustedProxyOptions proxyOptions = proxyScope.Options;
        proxyOptions.StoreFileName = $"trusted_proxies_test_{Guid.NewGuid():N}.txt";
        proxyOptions.MaxTrustedProxies = 10;
        proxyOptions.MaxConnectionsPerTrustedProxy = 20;
        proxyOptions.MaxAttemptsPerTrustedProxyWindow = 1000;

        string path = WriteTrustedProxies(proxyOptions.StoreFileName, "192.168.79.5");
        try
        {
            ConnectionQuotaOptions quotaOptions = new()
            {
                MaxConnectionsPerSubnet = 2,
                MaxSubnetConnectionsPerWindow = 100,
                ConnectionRateWindow = TimeSpan.FromMinutes(10)
            };
            using ConnectionGuard guard = new(quotaOptions);

            IPEndPoint proxy = new(IPAddress.Parse("192.168.79.5"), 443);
            for (int i = 0; i < 5; i++)
            {
                guard.TryAccept(proxy).Should().BeTrue();
            }

            guard.TryAccept(new IPEndPoint(IPAddress.Parse("192.168.79.6"), 443)).Should().BeTrue();
            guard.TryAccept(new IPEndPoint(IPAddress.Parse("192.168.79.7"), 443)).Should().BeTrue();

            // The operator removes the proxy from the trusted list while its connections are still open.
            _ = WriteTrustedProxies(proxyOptions.StoreFileName, "10.0.0.1");
            ReloadAccessList(guard);

            for (int i = 0; i < 5; i++)
            {
                guard.Release(proxy);
            }

            // The proxy's connections never took subnet slots, so closing them must not free the neighbours' slots.
            guard.TryAccept(new IPEndPoint(IPAddress.Parse("192.168.79.8"), 443))
                 .Should().BeFalse("two ordinary peers still hold the subnet's MaxConnectionsPerSubnet = 2");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string WriteTrustedProxies(string fileName, params string[] entries)
    {
        string path = Path.Combine(Nalix.Environment.IO.Directories.ConfigurationDirectory, fileName);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            _ = Directory.CreateDirectory(dir);
        }

        File.WriteAllLines(path, entries);
        return path;
    }

    private static void ReloadAccessList(ConnectionGuard guard)
    {
        object accessList = typeof(ConnectionGuard)
            .GetField("_accessList", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(guard)!;
        _ = accessList.GetType().GetMethod("Reload")!.Invoke(accessList, null);
    }

    [Fact]
    public void TryAccept_WhenTrustedProxyClosesAllConnections_KeepsAttemptWindow()
    {
        using ConfigurationOptionsScope<TrustedProxyOptions> proxyScope = new();
        TrustedProxyOptions proxyOptions = proxyScope.Options;
        proxyOptions.StoreFileName = $"trusted_proxies_test_{Guid.NewGuid():N}.txt";
        proxyOptions.MaxTrustedProxies = 10;
        proxyOptions.MaxConnectionsPerTrustedProxy = 20;
        proxyOptions.MaxAttemptsPerTrustedProxyWindow = 30;

        string path = System.IO.Path.Combine(Nalix.Environment.IO.Directories.ConfigurationDirectory, proxyOptions.StoreFileName);
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
        {
            System.IO.Directory.CreateDirectory(dir);
        }

        System.IO.File.WriteAllLines(path, new[] { "192.168.78.5" });

        try
        {
            ConnectionQuotaOptions quotaOptions = new()
            {
                MaxConnectionsPerWindow = 10,
                MaxConnectionsPerSubnet = 100,
                MaxSubnetConnectionsPerWindow = 1000,
                MinConnectionIntervalMs = 0,
                ConnectionRateWindow = TimeSpan.FromMinutes(10)
            };
            using ConnectionGuard guard = new(quotaOptions);

            IPEndPoint trustedProxy = new(IPAddress.Parse("192.168.78.5"), 443);

            // Short connections, one at a time: each close leaves the proxy with zero connections.
            for (int i = 0; i < 30; i++)
            {
                guard.TryAccept(trustedProxy).Should().BeTrue($"attempt {i + 1} is within MaxAttemptsPerTrustedProxyWindow");
                guard.Release(trustedProxy);
            }

            guard.TryAccept(trustedProxy).Should().BeFalse(
                "the 31st attempt in the window exceeds MaxAttemptsPerTrustedProxyWindow = 30, however often the proxy went idle");
        }
        finally
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
    }

    [Fact]
    public void CurrentDifficulty_WhenAdaptiveModeEnabled_ScalesBasedOnEwmaRate()
    {
        ConnectionQuotaOptions options = new()
        {
            EnableAdaptiveMode = true,
            AdaptivePowMinDifficulty = 12,
            AdaptivePowMaxDifficulty = 24,
            AdaptivePowStartRate = 10,
            AdaptivePowMaxRate = 100,
            EnableCapacityBasedPoW = false
        };
        using ConnectionGuard guard = new(options);

        // Access internal field _ewmaConnectionRate to simulate rate changes
        object rateMeter = typeof(ConnectionGuard).GetField("_rateMeter", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(guard)!;
        System.Reflection.FieldInfo? ewmaField = typeof(ConnectionRateMeter).GetField("_ewmaConnectionRate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        
        // Test Min
        ewmaField!.SetValue(rateMeter, 5.0);
        guard.CurrentDifficulty.Should().Be(12);

        // Test Max
        ewmaField.SetValue(rateMeter, 150.0);
        guard.CurrentDifficulty.Should().Be(24);

        // Test Scaling (Midpoint)
        ewmaField.SetValue(rateMeter, 55.0); // (55-10)/90 = 45/90 = 0.5. diff = 12 + 0.5*12 = 18
        guard.CurrentDifficulty.Should().Be(18);
    }

    [Fact]
    public void CurrentDifficulty_WhenAdaptiveModeDisabled_ReturnsMinDifficulty()
    {
        ConnectionQuotaOptions options = new()
        {
            EnableAdaptiveMode = false,
            AdaptivePowMinDifficulty = 15,
            AdaptivePowMaxDifficulty = 24
        };
        using ConnectionGuard guard = new(options);

        object rateMeter = typeof(ConnectionGuard).GetField("_rateMeter", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(guard)!;
        System.Reflection.FieldInfo? ewmaField = typeof(ConnectionRateMeter).GetField("_ewmaConnectionRate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        ewmaField!.SetValue(rateMeter, 200.0); // Rate is high, but adaptive is disabled

        guard.CurrentDifficulty.Should().Be(15);
    }

    [Fact]
    public void TryAccept_WithIPv4MappedToIPv6_ReleasesSubnetSlotCorrectly()
    {
        // Regression test: dual-stack (DualMode) sockets surface IPv4 clients as
        // IPv4-mapped-IPv6 (::ffff:a.b.c.d), whose AddressFamily is InterNetworkV6.
        // TRY_ACQUIRE_SUBNET_SLOT used to key off that raw AddressFamily while Release()
        // normalizes to plain IPv4 first via SocketEndpoint -- so accept incremented the
        // IPv6 subnet map and release decremented the (never-incremented) IPv4 map,
        // permanently leaking a slot per request until MaxConnectionsPerSubnet was hit
        // and every subsequent connection from that /24 was rejected forever.
        ConnectionQuotaOptions options = new()
        {
            MaxConnectionsPerSubnet = 5,
            MaxSubnetConnectionsPerWindow = 1000,
            MaxConnectionsPerIpAddress = 1000,
            MaxConnectionsPerWindow = 1000
        };
        using ConnectionGuard guard = new(options);

        byte[] subnetPrefix = Guid.NewGuid().ToByteArray();
        IPEndPoint MappedEndpoint(byte lastOctet)
        {
            IPAddress v4 = new(new byte[] { (byte)(subnetPrefix[0] % 126 + 1), subnetPrefix[1], subnetPrefix[2], lastOctet });
            IPAddress mapped = v4.MapToIPv6();
            mapped.AddressFamily.Should().Be(System.Net.Sockets.AddressFamily.InterNetworkV6);
            return new IPEndPoint(mapped, 12345);
        }

        // Fill the subnet slot (limit = 5) using IPv4-mapped-IPv6 addresses, as a dual-stack
        // listener would surface them.
        for (int i = 0; i < 5; i++)
        {
            guard.TryAccept(MappedEndpoint((byte)i)).Should().BeTrue();
        }

        // Subnet is now full -- next accept from the same /24 must be rejected.
        guard.TryAccept(MappedEndpoint(200)).Should().BeFalse();

        // Release all 5 accepted slots (as DevOps endpoints do post-request).
        for (int i = 0; i < 5; i++)
        {
            guard.Release(MappedEndpoint((byte)i));
        }

        // Without the fix, release decrements the wrong (IPv4) map and the subnet stays
        // permanently exhausted -- this would return false forever.
        guard.TryAccept(MappedEndpoint(201)).Should().BeTrue();
    }

    [Fact]
    public void VerifySolution_WithSolvedChallenge_ReturnsTrue()
    {
        (Nalix.Abstractions.Primitives.Bytes32 nonce, Nalix.Abstractions.Primitives.Bytes32 mac) = Nalix.Codec.Security.ProofOfWork.CreateChallenge(12, 822522449546468353, 189525343);
        long solution = Nalix.Codec.Security.ProofOfWorkSolver.SolveChallenge(nonce.AsSpan(), 12, 189525343);
        bool verifyResult = Nalix.Codec.Security.ProofOfWork.VerifySolution(nonce.AsSpan(), 12, 189525343, 822522449546468353, mac.AsSpan(), solution);
        verifyResult.Should().BeTrue();
    }

    [Fact]
    public void TryAccept_WhenSubnetExceedsWindowLimitWithinOneWindow_RejectsTheExcessSource()
    {
        ConnectionQuotaOptions options = new()
        {
            MaxSubnetConnectionsPerWindow = 100,
            MaxConnectionsPerSubnet = 1000,
            ConnectionRateWindow = TimeSpan.FromMinutes(10)
        };
        using ConnectionGuard guard = new(options);

        bool lastAccepted = true;
        for (int i = 1; i <= 101; i++)
        {
            IPEndPoint endpoint = new(IPAddress.Parse($"11.22.33.{i}"), 40000);
            lastAccepted = guard.TryAccept(endpoint);
            if (lastAccepted)
            {
                guard.Release(endpoint);
            }
        }

        lastAccepted.Should().BeFalse("101 distinct sources in one /24 within one window exceed MaxSubnetConnectionsPerWindow = 100");
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8::7", "2001:db8:0:0:0:0:0:7")]
    public void TryAcceptSocketEndpoint_WhenTraceEnabled_LogsAddressWithoutNulPadding(string address, string logged)
    {
        System.Collections.Concurrent.ConcurrentQueue<string> messages = new();
        using IDisposable subscription = Nalix.Network.DiagnosticsEvents.Source.Subscribe(new LogObserver(messages));
        using ConnectionGuard guard = new(new ConnectionQuotaOptions());
        IPEndPoint endpoint = new(IPAddress.Parse(address), 40000);

        guard.TryAccept(Nalix.Network.Internal.Transport.SocketEndpoint.FromEndPoint(endpoint)).Should().BeTrue();
        guard.Release(endpoint);

        // The address is formatted into a fixed-width string sized for the longest address; the unused tail must not
        // end up in the log as NUL characters between the address and the next field.
        messages.Should().ContainSingle(m => m.StartsWith("allow endpoint endpoint=" + logged, StringComparison.Ordinal))
            .Which.Should().MatchRegex(@"^allow endpoint endpoint=[0-9a-f:.]+ current=1 limit=\d+$");
    }

    private sealed class LogObserver(System.Collections.Concurrent.ConcurrentQueue<string> messages) : IObserver<System.Collections.Generic.KeyValuePair<string, object?>>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(System.Collections.Generic.KeyValuePair<string, object?> value)
        {
            if (value.Value is Nalix.Abstractions.Diagnostics.DiagnosticLog { Tag: "NW.ConnectionGuard:TryAccept" } log)
            {
                messages.Enqueue(log.Message);
            }
        }
    }
}
