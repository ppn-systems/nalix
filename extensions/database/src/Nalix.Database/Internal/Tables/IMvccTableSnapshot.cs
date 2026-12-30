// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Internal.Tables;

internal interface IMvccTableSnapshot : IDisposable
{
    TableId TableId { get; }

    int RowCount { get; }
}
