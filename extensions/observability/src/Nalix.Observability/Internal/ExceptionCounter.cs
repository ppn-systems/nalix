// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.ExceptionServices;
using Nalix.Environment.Diagnostics;

namespace Nalix.Observability.Internal;

/// <summary>
/// Counts the exceptions thrown in the process since <see cref="Start"/>, caught or not. Like .NET's
/// <c>dotnet.exceptions</c> it counts every throw, so an exception that passes through several <c>await</c>s
/// counts more than once.
/// </summary>
internal static class ExceptionCounter
{
    private static readonly ShardedCounter s_throws = new();
    private static int s_started;

    /// <summary>Gets the number of throws counted.</summary>
    public static long Count => s_throws.Sum();

    /// <summary>Starts counting; later calls do nothing.</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref s_started, 1) == 0)
        {
            AppDomain.CurrentDomain.FirstChanceException += ON_THROW;
        }
    }

    // Runs inside every throw: it must not look at the exception, allocate or throw.
    private static void ON_THROW(object? sender, FirstChanceExceptionEventArgs e) => s_throws.Increment();
}
