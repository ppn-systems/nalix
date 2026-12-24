// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Rbac.Tests;

internal static class TestCollections
{
    public const string RbacConfiguration = "RbacConfiguration";
}

[CollectionDefinition(TestCollections.RbacConfiguration, DisableParallelization = true)]
public sealed class RbacConfigurationCollectionDefinition
{
}
