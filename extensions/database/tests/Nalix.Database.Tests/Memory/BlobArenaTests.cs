// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Memory;

namespace Nalix.Database.Tests.Memory;

public sealed class BlobArenaTests
{
    [Fact]
    public void WriteAndRead_StringAndBinaryAcrossSegments_RoundTripsExactData()
    {
        using BlobArena arena = new(4096);

        BlobHandle strHandle = arena.WriteString("hello-nalix-database");
        byte[] largePayload = new byte[5000];
        largePayload[0] = 0x11;
        largePayload[^1] = 0x99;
        BlobHandle binHandle = arena.WriteBlob(largePayload);

        Assert.Equal("hello-nalix-database", arena.ReadString(strHandle));
        ReadOnlySpan<byte> readBack = arena.ReadBlob(binHandle);
        Assert.Equal(5000, readBack.Length);
        Assert.Equal((byte)0x11, readBack[0]);
        Assert.Equal((byte)0x99, readBack[^1]);
    }
}
