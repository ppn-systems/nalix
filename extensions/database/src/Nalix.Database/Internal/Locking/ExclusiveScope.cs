// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Internal.Locking;

/// <summary>
/// Holds the writer gate and the state lock of a data source, so that no reader, writer or checkpoint runs beside it.
/// </summary>
internal readonly ref struct ExclusiveScope
{
    private readonly Lock _ioGate;
    private readonly ReaderWriterLockSlim _stateLock;

    public ExclusiveScope(Lock ioGate, ReaderWriterLockSlim stateLock)
    {
        _ioGate = ioGate;
        _stateLock = stateLock;
        ioGate.Enter();
        try
        {
            stateLock.EnterWriteLock();
        }
        catch
        {
            ioGate.Exit();
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            _stateLock.ExitWriteLock();
        }
        finally
        {
            _ioGate.Exit();
        }
    }
}
