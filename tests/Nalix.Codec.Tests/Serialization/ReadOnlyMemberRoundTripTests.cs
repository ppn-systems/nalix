// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.Serialization;
using Nalix.Codec.Tests.TestSupport;

namespace Nalix.Codec.Tests.Serialization;

public sealed class ReadOnlyMemberRoundTripTests
{
    [Fact]
    public void RoundTrip_ClassWithCreateAndComputedProperty_RestoresInstance()
    {
        ComputedMemberDto input = ComputedMemberDto.Create();
        input.A = 21;

        byte[] buffer = LiteSerializer.Serialize(input);
        ComputedMemberDto output = null!;
        int read = LiteSerializer.Deserialize(buffer, ref output);

        Assert.NotNull(output);
        Assert.Equal(21, output.A);
        Assert.Equal(42, output.Computed);
        Assert.Equal(buffer.Length, read);
    }

    [Fact]
    public void RoundTrip_NestedStructWithComputedProperty_KeepsFollowingMembersInSync()
    {
        ComputedMemberOuter input = ComputedMemberOuter.Create();
        input.Inner = new ComputedMemberStruct { A = 5 };
        input.Tail = 99;

        byte[] buffer = LiteSerializer.Serialize(input);
        ComputedMemberOuter output = null!;
        int read = LiteSerializer.Deserialize(buffer, ref output);

        Assert.Equal(5, output.Inner.A);
        Assert.Equal(99, output.Tail);
        Assert.Equal(buffer.Length, read);
    }
}
