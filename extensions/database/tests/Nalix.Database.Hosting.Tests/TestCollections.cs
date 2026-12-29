// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Hosting.Tests;

internal static class TestCollections
{
    public const string Host = "DatabaseHost";
}

[CollectionDefinition(TestCollections.Host, DisableParallelization = true)]
public sealed class DatabaseHostCollection
{
}
