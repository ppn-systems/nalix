// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Environment.Memory;
using Nalix.Framework.Memory.Buffers;
using Nalix.Framework.Memory.Objects;

namespace Nalix.Benchmarks.Shared.Helpers;

/// <summary>The pools a server built with Nalix.Hosting uses.</summary>
public static class HostingPools
{
    public static void Configure()
    {
        ObjectPoolManager objects = new();
        ObjectPoolManager.Configure(objects);
        BufferLease.ByteArrayPool.Configure(new BufferPoolManager());
        BufferLease.Configure(objects);
    }
}
