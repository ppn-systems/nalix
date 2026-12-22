// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Analyzers.Analyzers.Leases;

/// <summary>The states a followed lease can be in. They are flags: a lease can be in several states where paths meet.</summary>
internal static class LeaseStates
{
    internal const byte Null = 1;
    internal const byte Owned = 2;
    internal const byte Released = 4;
    internal const byte Borrowed = 8;
    internal const byte Escaped = 16;
}
