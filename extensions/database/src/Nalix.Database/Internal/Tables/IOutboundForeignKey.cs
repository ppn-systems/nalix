// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Internal.Tables;

internal interface IOutboundForeignKey<TRow>
    where TRow : struct
{
    void ValidateReference(in TRow row);
}
