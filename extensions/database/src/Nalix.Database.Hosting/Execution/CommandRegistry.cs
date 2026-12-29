// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;

namespace Nalix.Database.Hosting.Execution;

/// <summary>
/// Stores registered named transactional <c>[Command]</c> and asynchronous <c>[Procedure]</c> handlers.
/// </summary>
public sealed class CommandRegistry
{
    private readonly ConcurrentDictionary<string, Func<DatabaseTransaction, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>> _commands =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, Func<ProcedureContext, ReadOnlyMemory<byte>, ValueTask<ReadOnlyMemory<byte>>>> _procedures =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a transactional command handler under <paramref name="name"/>.
    /// </summary>
    public void RegisterCommand(
        string name,
        Func<DatabaseTransaction, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        _commands[name] = handler;
    }

    /// <summary>
    /// Registers an asynchronous procedure handler under <paramref name="name"/>.
    /// </summary>
    public void RegisterProcedure(
        string name,
        Func<ProcedureContext, ReadOnlyMemory<byte>, ValueTask<ReadOnlyMemory<byte>>> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        _procedures[name] = handler;
    }

    internal bool TryGetCommand(
        string name,
        out Func<DatabaseTransaction, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>? handler)
        => _commands.TryGetValue(name, out handler);

    internal bool TryGetProcedure(
        string name,
        out Func<ProcedureContext, ReadOnlyMemory<byte>, ValueTask<ReadOnlyMemory<byte>>>? handler)
        => _procedures.TryGetValue(name, out handler);
}
