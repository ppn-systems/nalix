// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Nalix.SDK.Transport;

namespace Nalix.SDK.Benchmarks;

/// <summary>What the loopback rows report besides time and bytes, all read from outside the SDK.</summary>
internal static unsafe class Counters
{
    private static readonly delegate* unmanaged<long> s_writes = Find("nalix_socket_writes");
    private static readonly delegate* unmanaged<long> s_reads = Find("nalix_socket_reads");

    internal static long SocketWrites => s_writes is null ? 0 : s_writes();

    internal static long SocketReads => s_reads is null ? 0 : s_reads();

    internal static TimeSpan ProcessorTime => Process.GetCurrentProcess().TotalProcessorTime;

    /// <summary>The send lock of the session, to count the senders that find it held.</summary>
    internal static SemaphoreSlim SendLock(TcpSession session)
    {
        const BindingFlags Field = BindingFlags.Instance | BindingFlags.NonPublic;
        object sender = typeof(TcpSession).GetField("_sender", Field)!.GetValue(session)!;
        return (SemaphoreSlim)sender.GetType().GetField("_sendLock", Field)!.GetValue(sender)!;
    }

    internal static string Format(double processorMicroseconds, long writes, long reads, long frames, long replies, double locked)
    {
        string writesPerFrame = s_writes is null ? "-" : ((double)writes / frames).ToString("F3", CultureInfo.InvariantCulture);
        string repliesPerRead = s_reads is null || replies == 0 ? "-" : ((double)replies / reads).ToString("F1", CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"{processorMicroseconds:F2}\t{writesPerFrame}\t{repliesPerRead}\t{locked:P1}");
    }

    // Present only when SocketCalls.c is preloaded.
    private static delegate* unmanaged<long> Find(string name)
        => NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), name, out nint address)
            ? (delegate* unmanaged<long>)address
            : null;
}
