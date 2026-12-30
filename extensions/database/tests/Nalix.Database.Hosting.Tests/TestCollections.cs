// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Hosting.Tests;

public static class TestCollections
{
    public const string DatabaseHost = "DatabaseHost";
}

[CollectionDefinition(TestCollections.DatabaseHost, DisableParallelization = true)]
public sealed class DatabaseHostCollection;
