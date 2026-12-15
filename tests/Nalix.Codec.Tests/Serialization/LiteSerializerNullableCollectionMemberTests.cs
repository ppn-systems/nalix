// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Tests.Serialization;

public sealed partial class LiteSerializerNullableCollectionMemberTests
{
    [Fact]
    public void Deserialize_WhenListOfNullableGeneratedStructsMember_RoundTripsTheItems()
    {
        GeneratedStructCollectionHolder input = new() { Items = [new GeneratedCell { X = 1, Name = "a" }, null] };

        GeneratedStructCollectionHolder output = RoundTrip(input);

        Assert.NotNull(output.Items);
        Assert.Equal(2, output.Items.Count);
        Assert.Equal("a", output.Items[0]?.Name);
        Assert.Null(output.Items[1]);
    }

    [Fact]
    public void Deserialize_WhenArrayOfNullableGeneratedStructsMember_RoundTripsTheItems()
    {
        GeneratedStructCollectionHolder input = new() { Cells = [null, new GeneratedCell { X = 2, Name = "b" }] };

        GeneratedStructCollectionHolder output = RoundTrip(input);

        Assert.NotNull(output.Cells);
        Assert.Null(output.Cells[0]);
        Assert.Equal(2, output.Cells[1]?.X);
        Assert.Equal("b", output.Cells[1]?.Name);
    }

    [Fact]
    public void Deserialize_WhenListOfNullableTuplesMember_RoundTripsTheItems()
    {
        GeneratedStructCollectionHolder input = new() { Pairs = [(7, "abc"), null] };

        GeneratedStructCollectionHolder output = RoundTrip(input);

        Assert.Equal([(7, "abc"), null], output.Pairs);
    }

    [Fact]
    public void Deserialize_WhenReadOnlyListOfNullablePrimitivesMember_RoundTripsTheItems()
    {
        BuiltInNullableCollectionHolder input = new() { Numbers = [1, null, 3] };

        BuiltInNullableCollectionHolder output = RoundTrip(input);

        Assert.Equal([1, null, 3], output.Numbers);
    }

    [Fact]
    public void Deserialize_WhenImmutableArrayOfNullablePrimitivesMember_RoundTripsTheItems()
    {
        BuiltInNullableCollectionHolder input = new() { Frozen = [null, 5] };

        BuiltInNullableCollectionHolder output = RoundTrip(input);

        Assert.Equal([null, 5], output.Frozen);
    }

    [Fact]
    public void Deserialize_WhenSetQueueAndStackOfNullableValuesMembers_RoundTripTheItems()
    {
        Guid id = Guid.NewGuid();
        BuiltInNullableCollectionHolder input = new()
        {
            Set = [1, null],
            Waiting = new Queue<long?>([10, null, 30]),
            Ids = new Stack<Guid?>([id, null]),
            Levels = [Level.High, null],
        };

        BuiltInNullableCollectionHolder output = RoundTrip(input);

        Assert.True(output.Set!.SetEquals([1, null]));
        Assert.Equal([10, null, 30], output.Waiting);
        Assert.Equal(input.Ids, output.Ids);
        Assert.Equal([Level.High, null], output.Levels);
    }

    private static T RoundTrip<T>(T input) => LiteSerializer.Deserialize<T>(LiteSerializer.Serialize(input), out _)!;

    public enum Level : byte
    {
        Low = 1,
        High = 2,
    }

    [GenerateFormatter]
    public partial struct GeneratedCell
    {
        public int X;
        public string? Name;
    }

    [GenerateFormatter]
    public sealed partial class GeneratedStructCollectionHolder
    {
        public List<GeneratedCell?>? Items { get; set; }

        public GeneratedCell?[]? Cells { get; set; }

        public List<(int, string)?>? Pairs { get; set; }

        public static GeneratedStructCollectionHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class BuiltInNullableCollectionHolder
    {
        public IReadOnlyList<int?>? Numbers { get; set; }

        public ImmutableArray<int?> Frozen { get; set; }

        public HashSet<int?>? Set { get; set; }

        public Queue<long?>? Waiting { get; set; }

        public Stack<Guid?>? Ids { get; set; }

        public IReadOnlyList<Level?>? Levels { get; set; }

        public static BuiltInNullableCollectionHolder Create() => new();
    }
}
