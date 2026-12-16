// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Network.Internal.Transport;
using TransportAsyncCallback = Nalix.Network.Internal.Transport.AsyncCallback;
using Nalix.Network.Options;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

[Collection(TestCollections.AsyncCallback)]
public sealed class AsyncCallbackFairnessTests
{
    private static readonly MethodInfo s_reserve = typeof(TransportAsyncCallback).GetMethod("TRY_RESERVE_ENDPOINT_SLOT", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_release = typeof(TransportAsyncCallback).GetMethod("RELEASE_ENDPOINT_SLOT", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly FieldInfo s_processMap = typeof(TransportAsyncCallback).GetField("s_perIpProcessMap", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void TryReserveEndpointSlot_WhenSlotAheadOfOwnSlotIsFreed_DoesNotExceedPerIpCap()
    {
        int mapLength = ((long[])s_processMap.GetValue(null)!).Length;
        int max = ConfigurationManager.Instance.Get<NetworkCallbackOptions>().MaxPendingPerIp;

        // Two endpoints whose hashes share a home slot: the first one takes it, the second the next probe.
        int homeHash = 0x2A5A_0000 - (0x2A5A_0000 % mapLength) + 7;
        HashedEndpoint first = new(homeHash);
        HashedEndpoint second = new(homeHash + mapLength);

        int firstHeld = 0;
        int secondHeld = 0;
        try
        {
            Reserve(first).Should().BeTrue();
            firstHeld++;

            for (int i = 0; i < max; i++)
            {
                Reserve(second).Should().BeTrue();
                secondHeld++;
            }

            Reserve(second).Should().BeFalse("the endpoint is at its per-IP cap");

            // The home slot drains; the second endpoint is still at its cap in the next slot.
            Release(first);
            firstHeld--;

            bool overCap = Reserve(second);
            if (overCap)
            {
                secondHeld++;
            }

            overCap.Should().BeFalse("a freed slot in front of the endpoint's own slot must not grant a second quota");

            Release(second);
            secondHeld--;
            Reserve(second).Should().BeTrue("a released callback frees one slot of the endpoint's quota");
            secondHeld++;
        }
        finally
        {
            for (; firstHeld > 0; firstHeld--)
            {
                Release(first);
            }

            for (; secondHeld > 0; secondHeld--)
            {
                Release(second);
            }
        }
    }

    [Fact]
    public void TryReserveEndpointSlot_WhenWholeProbeChainHeldByOthers_RejectsEndpoint()
    {
        int mapLength = ((long[])s_processMap.GetValue(null)!).Length;
        int homeHash = 0x3B6B_0000 - (0x3B6B_0000 % mapLength) + 11;

        HashedEndpoint[] holders = new HashedEndpoint[12];
        int held = 0;
        try
        {
            for (; held < holders.Length; held++)
            {
                holders[held] = new HashedEndpoint(homeHash + (held * mapLength));
                Reserve(holders[held]).Should().BeTrue();
            }

            Reserve(new HashedEndpoint(homeHash + (holders.Length * mapLength))).Should().BeFalse("every slot it may probe belongs to another endpoint");
        }
        finally
        {
            for (int i = 0; i < held; i++)
            {
                Release(holders[i]);
            }
        }
    }

    private static bool Reserve(INetworkEndpoint endpoint)
    {
        object?[] args = [endpoint, CallbackLane.Process, 0];
        return (bool)s_reserve.Invoke(null, args)!;
    }

    private static void Release(INetworkEndpoint endpoint) => _ = s_release.Invoke(null, [endpoint, CallbackLane.Process]);

    private sealed class HashedEndpoint(int hash) : INetworkEndpoint
    {
        public string Address => "198.51.100.7";

        public int Port => 0;

        public bool HasPort => false;

        public bool IsIPv6 => false;

        public override int GetHashCode() => hash;

        public override bool Equals(object? obj) => ReferenceEquals(this, obj);
    }
}
