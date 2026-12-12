// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;

namespace Nalix.Codec.Tests.TestSupport;

/// <summary>
/// Test-only type: a class with Create() and an unattributed computed property the deserializer cannot assign.
/// </summary>
[GenerateFormatter]
public sealed class ComputedMemberDto
{
    public static ComputedMemberDto Create() => new();

    [SerializeOrder(0)]
    public int A { get; set; }

    public int Computed => this.A * 2;
}

/// <summary>
/// Test-only type: a struct with an unattributed computed property the deserializer cannot assign.
/// </summary>
[GenerateFormatter]
public struct ComputedMemberStruct
{
    [SerializeOrder(0)]
    public int A;

    public readonly int B => 7;
}

/// <summary>
/// Test-only type: <see cref="ComputedMemberStruct"/> followed by another member, to detect wire desync.
/// </summary>
[GenerateFormatter]
public sealed class ComputedMemberOuter
{
    public static ComputedMemberOuter Create() => new();

    [SerializeOrder(0)]
    public ComputedMemberStruct Inner { get; set; }

    [SerializeOrder(1)]
    public int Tail { get; set; }
}
