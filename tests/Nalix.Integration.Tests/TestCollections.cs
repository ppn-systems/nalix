// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Xunit;

namespace Nalix.Integration.Tests;

/// <summary>
/// Names of the xUnit collections used by this test assembly. Tests that touch process-wide state join one of
/// these so they never run concurrently with each other.
/// </summary>
public static class TestCollections
{
    /// <summary>Tests that read or mutate the shared network option instances in ConfigurationManager.</summary>
    public const string NetworkConfig = "NetworkConfigTests";

    /// <summary>Dispatch busy-spin regression tests that need the whole machine to themselves.</summary>
    public const string DispatchChurn = "Dispatch churn serial";

    /// <summary>Tests that count the buffers out of the process-wide pool, which no other test may use meanwhile.</summary>
    public const string BufferAccounting = "Buffer accounting serial";

    /// <summary>Tests that look at the diagnostic listeners and the event memory, which belong to the process.</summary>
    public const string ObservationEvents = "ObservationEventsTests";
}

[CollectionDefinition(TestCollections.NetworkConfig)]
public sealed class NetworkConfigCollection;

[CollectionDefinition(TestCollections.DispatchChurn, DisableParallelization = true)]
public sealed class DispatchChurnCollection;

[CollectionDefinition(TestCollections.BufferAccounting, DisableParallelization = true)]
public sealed class BufferAccountingCollection;

[CollectionDefinition(TestCollections.ObservationEvents, DisableParallelization = true)]
public sealed class ObservationEventsCollection;
