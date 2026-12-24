// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Nalix.SDK.Transport;

namespace Nalix.SDK.Benchmarks;

/// <summary>What the loopback rows report besides time and bytes, all read from outside the SDK.</summary>
internal static class Counters
{
    internal static TimeSpan ProcessorTime => Process.GetCurrentProcess().TotalProcessorTime;

    /// <summary>The send lock of the session, to count the senders that find it held.</summary>
    internal static SemaphoreSlim SendLock(TcpSession session)
    {
        const BindingFlags Field = BindingFlags.Instance | BindingFlags.NonPublic;
        object sender = typeof(TcpSession).GetField("_sender", Field)!.GetValue(session)!;
        return (SemaphoreSlim)sender.GetType().GetField("_sendLock", Field)!.GetValue(sender)!;
    }

    internal static string Format(double processorMicroseconds, double locked)
        => string.Create(CultureInfo.InvariantCulture, $"{processorMicroseconds:F2}\t{locked:P1}");
}
