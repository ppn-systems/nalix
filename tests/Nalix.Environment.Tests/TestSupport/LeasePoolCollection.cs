// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Environment.Tests.TestSupport;

/// <summary>Tests that replace the process-wide buffer or lease pools and count what comes back to them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LeasePoolCollection
{
    public const string Name = "LeasePool";
}
