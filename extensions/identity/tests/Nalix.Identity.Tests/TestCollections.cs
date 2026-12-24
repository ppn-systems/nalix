// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Identity.Tests;

internal static class TestCollections
{
    public const string IdentityConfiguration = "IdentityConfiguration";
}

[CollectionDefinition(TestCollections.IdentityConfiguration, DisableParallelization = true)]
public sealed class IdentityConfigurationCollectionDefinition
{
}
