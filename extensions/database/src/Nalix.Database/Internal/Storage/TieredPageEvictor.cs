// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Internal.Storage;

internal delegate void TieredPageEvictor<TRow>(uint pageId, TRow[] slots, ulong[] occupiedBits, int liveRowCount)
    where TRow : struct;
