// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Nalix.Harness.Socket.Connection;

/// <summary>
/// Controls how a client session chooses its simulated source IPv4 address.
/// </summary>
public enum SimulatedIpMode
{
    /// <summary>Do not spoof; use the real OS source address.</summary>
    Disabled = 0,

    /// <summary>Generate a random non-reserved public IPv4 address per connection.</summary>
    RandomPublicIpv4 = 1,

    /// <summary>Generate a random host IPv4 address inside a configured CIDR block.</summary>
    RandomFromCidr = 2,

    /// <summary>Use a fixed custom IPv4 address.</summary>
    FixedCustomIp = 3
}

/// <summary>
/// Generates valid IPv4 addresses for multi-IP load simulation.
/// </summary>
public static class SimulatedIpGenerator
{
    private const string DefaultCidr = "45.76.0.0/16";

    /// <summary>
    /// Returns a simulated IPv4 string according to <paramref name="mode"/>, or <see langword="null"/> when disabled.
    /// </summary>
    public static string? NextIpString(SimulatedIpMode mode, string? customIpOrCidr = null)
    {
        return mode switch
        {
            SimulatedIpMode.Disabled => null,
            SimulatedIpMode.FixedCustomIp => ParseFixedIpv4(customIpOrCidr),
            SimulatedIpMode.RandomFromCidr => NextFromCidr(customIpOrCidr),
            SimulatedIpMode.RandomPublicIpv4 => NextPublicIpv4(),
            _ => null
        };
    }

    private static string ParseFixedIpv4(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && IPAddress.TryParse(raw.Trim(), out IPAddress? ip)
            && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return ip.ToString();
        }

        return "203.0.113.10";
    }

    private static string NextFromCidr(string? rawCidr)
    {
        string input = string.IsNullOrWhiteSpace(rawCidr) ? DefaultCidr : rawCidr.Trim();
        int slash = input.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0
            || !IPAddress.TryParse(input[..slash], out IPAddress? baseIp)
            || baseIp.AddressFamily != AddressFamily.InterNetwork
            || !int.TryParse(input[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int prefix)
            || prefix < 8
            || prefix > 30)
        {
            baseIp = IPAddress.Parse("45.76.0.0");
            prefix = 16;
        }

        byte[] bytes = baseIp.GetAddressBytes();
        uint baseAddr = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        uint hostMask = (1u << (32 - prefix)) - 1u;
        uint network = baseAddr & ~hostMask;
        uint randomHost = (uint)Random.Shared.NextInt64(1, hostMask);
        uint chosen = network | randomHost;

        byte b0 = (byte)(chosen >> 24);
        byte b1 = (byte)(chosen >> 16);
        byte b2 = (byte)(chosen >> 8);
        byte b3 = (byte)chosen;
        if (b3 is 0 or 255)
        {
            b3 = 1;
        }

        return $"{b0}.{b1}.{b2}.{b3}";
    }

    private static string NextPublicIpv4()
    {
        while (true)
        {
            byte b0 = (byte)Random.Shared.Next(1, 224);
            byte b1 = (byte)Random.Shared.Next(0, 256);
            byte b2 = (byte)Random.Shared.Next(0, 256);
            byte b3 = (byte)Random.Shared.Next(1, 255);

            if (!IsReservedOrPrivate(b0, b1, b2))
            {
                return $"{b0}.{b1}.{b2}.{b3}";
            }
        }
    }

    private static bool IsReservedOrPrivate(byte b0, byte b1, byte b2)
    {
        if (b0 is 0 or 10 or 127 || b0 >= 224)
        {
            return true;
        }

        if (b0 == 100 && b1 >= 64 && b1 <= 127)
        {
            return true;
        }

        if (b0 == 169 && b1 == 254)
        {
            return true;
        }

        if (b0 == 172 && b1 >= 16 && b1 <= 31)
        {
            return true;
        }

        if (b0 == 192 && (b1 == 168 || (b1 == 0 && (b2 == 0 || b2 == 2))))
        {
            return true;
        }

        if (b0 == 198 && (b1 is 18 or 19 || (b1 == 51 && b2 == 100)))
        {
            return true;
        }

        return b0 == 203 && b1 == 0 && b2 == 113;
    }
}
