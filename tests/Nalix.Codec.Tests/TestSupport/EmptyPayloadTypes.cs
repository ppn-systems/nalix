// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;

namespace Nalix.Codec.Tests.TestSupport;

/// <summary>
/// Test-only type: a generated-formatter class with no serialized members, so its payload is zero bytes.
/// </summary>
[GenerateFormatter]
public sealed class EmptyPayloadObject
{
    public static EmptyPayloadObject Create() => new();
}
