// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Codec.Security.Hashing;
using Nalix.Codec.Security.Primitives;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Host.Application;

/// <summary>
/// Coordinates administrative lifecycle transitions (runtime reload, process restart, shutdown)
/// between <see cref="Handlers.ControlHandlers"/> and the host supervisor loop.
/// </summary>
internal sealed class HostSupervisorSignal
{
    private static ReadOnlySpan<byte> KeyContext => "nalix-harness/admin-key"u8;

    private readonly byte[] _expectedDigest = new byte[32];
    private readonly long _startedTimestamp = Stopwatch.GetTimestamp();
    private readonly Lock _gate = new();
    private CancellationTokenSource? _generationCts;
    private ServerControlAction _pendingAction = ServerControlAction.Status;
    private int _reloadGeneration;

    public HostSupervisorSignal(string adminKey, bool initialTcpProxyProtocol = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(adminKey);
        this.TcpProxyProtocolEnabled = initialTcpProxyProtocol;

        byte[] keyBytes = Encoding.UTF8.GetBytes(adminKey);
        try
        {
            HmacKeccak256.Compute(keyBytes, KeyContext, _expectedDigest);
        }
        finally
        {
            MemorySecurity.ZeroMemory(keyBytes);
        }
    }

    public bool TcpProxyProtocolEnabled { get; private set; }

    public int ReloadGeneration => Volatile.Read(ref _reloadGeneration);

    public long UptimeSeconds => (long)Stopwatch.GetElapsedTime(_startedTimestamp).TotalSeconds;

    public ServerControlAction PendingAction
    {
        get
        {
            lock (_gate)
            {
                return _pendingAction;
            }
        }
    }

    public void BeginGeneration(CancellationTokenSource generationCts)
    {
        ArgumentNullException.ThrowIfNull(generationCts);

        lock (_gate)
        {
            _generationCts = generationCts;
            _pendingAction = ServerControlAction.Status;
            _ = Interlocked.Increment(ref _reloadGeneration);
        }
    }

    public bool VerifyAdminKey(string candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        byte[] candidateBytes = Encoding.UTF8.GetBytes(candidate);
        Span<byte> candidateDigest = stackalloc byte[32];
        try
        {
            HmacKeccak256.Compute(candidateBytes, KeyContext, candidateDigest);
            return BitwiseOperations.FixedTimeEquals(candidateDigest, _expectedDigest);
        }
        finally
        {
            MemorySecurity.ZeroMemory(candidateBytes);
            MemorySecurity.ZeroMemory(candidateDigest);
        }
    }

    public void RequestTransition(ServerControlAction action)
    {
        if (action == ServerControlAction.Status)
        {
            return;
        }

        CancellationTokenSource? targetCts;
        lock (_gate)
        {
            if (action == ServerControlAction.EnableTcpProxyProtocol)
            {
                this.TcpProxyProtocolEnabled = true;
                _pendingAction = ServerControlAction.ReloadRuntime;
            }
            else if (action == ServerControlAction.DisableTcpProxyProtocol)
            {
                this.TcpProxyProtocolEnabled = false;
                _pendingAction = ServerControlAction.ReloadRuntime;
            }
            else
            {
                _pendingAction = action;
            }

            targetCts = _generationCts;
        }

        if (targetCts is not null)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(150).ConfigureAwait(false);
                try
                {
                    await targetCts.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                }
            });
        }
    }
}
