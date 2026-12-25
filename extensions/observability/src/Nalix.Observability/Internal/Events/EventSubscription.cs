// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Hosting;

namespace Nalix.Observability.Internal.Events;

/// <summary>
/// The one event memory of the process and the subscription that fills it.
/// </summary>
internal static class EventSubscription
{
    private static readonly Lock s_gate = new();
    private static IDisposable? s_forwarding;

    /// <summary>Gets the report of the memory, or <see langword="null"/> when no events are kept.</summary>
    public static EventReport? Current { get; private set; }

    /// <summary>Starts keeping events; while they are kept already, the memory stays as it is.</summary>
    public static void Start()
    {
        lock (s_gate)
        {
            if (Current is not null)
            {
                return;
            }

            EventMemory memory = new();
            s_forwarding = Bootstrap.ForwardDiagnostics(new EventReceiver(memory));
            Current = new EventReport(memory);
        }
    }

    /// <summary>Ends the subscription and drops the memory.</summary>
    public static void Stop()
    {
        lock (s_gate)
        {
            s_forwarding?.Dispose();
            s_forwarding = null;
            Current = null;
        }
    }
}
