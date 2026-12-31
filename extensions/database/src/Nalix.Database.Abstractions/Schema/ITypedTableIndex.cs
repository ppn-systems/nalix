// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Strongly typed secondary index query contract shared by hash and ordered B-tree-like indexes.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
/// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
/// <remarks>Infrastructure contract used by <c>Nalix.Database</c>; not intended for direct use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ITypedTableIndex<TRow, TColumn> : ITableIndex<TRow>
    where TRow : struct
{
    /// <summary>
    /// Attempts to locate the unique row address matching <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The indexed column value to look up.</param>
    /// <param name="address">Receives the matching <see cref="RowAddress"/> if found.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    bool TryFindUnique(TColumn value, out RowAddress address);

    /// <summary>
    /// Copies up to <paramref name="destination"/> length matching row addresses for <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The indexed column value to look up.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of addresses copied.</returns>
    int CopyMatches(TColumn value, Span<RowAddress> destination);

    /// <summary>
    /// Opens a zero-allocation cursor over all row addresses matching <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The indexed column value to look up.</param>
    /// <returns>An <see cref="IndexAddressCursor"/> yielding matching row addresses.</returns>
    IndexAddressCursor Seek(TColumn value);
}
