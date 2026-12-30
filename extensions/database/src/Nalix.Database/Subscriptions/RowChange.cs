// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Subscriptions;

/// <summary>
/// Represents a single incremental view transition emitted by a live table subscription.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <param name="action">
/// The view-relative transition (<see cref="ChangeAction.Insert"/>, <see cref="ChangeAction.Update"/>, or <see cref="ChangeAction.Delete"/>).
/// </param>
/// <param name="row">The row payload associated with this transition.</param>
public readonly struct RowChange<TRow>(ChangeAction action, TRow row)
    where TRow : struct
{
    /// <summary>
    /// Gets the view-relative change action.
    /// </summary>
    public ChangeAction Action { get; } = action;

    /// <summary>
    /// Gets the row payload.
    /// </summary>
    public TRow Row { get; } = row;
}
