// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Extensions;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// The in-flight requests of one <see cref="TransportSession"/>. Inbound frames and disconnects are handed to the
/// waiting requests directly, so a request does not allocate multicast event delegates to subscribe.
/// </summary>
internal sealed class PendingRequestTable
{
    private readonly Lock _lock = new();
    private IPendingRequestObserver?[] _slots = new IPendingRequestObserver?[8];
    private int _count;

    /// <summary>Adds <paramref name="observer"/>; it stays until <see cref="Unregister"/> or a disconnect removes it.</summary>
    internal void Register(IPendingRequestObserver observer)
    {
        lock (_lock)
        {
            IPendingRequestObserver?[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] is null)
                {
                    slots[i] = observer;
                    _ = Interlocked.Increment(ref _count);
                    return;
                }
            }

            int oldLen = slots.Length;
            IPendingRequestObserver?[] expanded = new IPendingRequestObserver?[oldLen * 2];
            Array.Copy(slots, expanded, oldLen);
            expanded[oldLen] = observer;
            _slots = expanded;
            _ = Interlocked.Increment(ref _count);
        }
    }

    /// <summary>Removes <paramref name="observer"/>. Does nothing when a disconnect already removed it.</summary>
    internal void Unregister(IPendingRequestObserver observer)
    {
        if (Volatile.Read(ref _count) == 0)
        {
            return;
        }

        lock (_lock)
        {
            IPendingRequestObserver?[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                if (ReferenceEquals(slots[i], observer))
                {
                    slots[i] = null;
                    _ = Interlocked.Decrement(ref _count);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Hands <paramref name="lease"/> to every observer waiting for its opcode. Observers run outside the lock.
    /// </summary>
    internal void DispatchMessage([Borrowed] IBufferLease lease)
    {
        if (Volatile.Read(ref _count) == 0 || lease.Length < PacketConstants.HeaderSize)
        {
            return;
        }

        ushort opCode = lease.Span.AsHeaderRef().OpCode;

        IPendingRequestObserver? obs0 = null;
        IPendingRequestObserver? obs1 = null;
        IPendingRequestObserver? obs2 = null;
        IPendingRequestObserver? obs3 = null;
        IPendingRequestObserver[]? overflow = null;
        int matchCount = 0;

        lock (_lock)
        {
            if (_count == 0)
            {
                return;
            }

            IPendingRequestObserver?[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                IPendingRequestObserver? obs = slots[i];
                if (obs is null || (obs.OpCode != opCode && !(obs.AcceptsDirective && opCode == Directive.StaticOpCode)))
                {
                    continue;
                }

                switch (matchCount)
                {
                    case 0:
                        obs0 = obs;
                        break;
                    case 1:
                        obs1 = obs;
                        break;
                    case 2:
                        obs2 = obs;
                        break;
                    case 3:
                        obs3 = obs;
                        break;
                    default:
                        overflow ??= ArrayPool<IPendingRequestObserver>.Shared.Rent(slots.Length);
                        overflow[matchCount - 4] = obs;
                        break;
                }

                matchCount++;
            }
        }

        if (matchCount == 0)
        {
            return;
        }

        obs0!.OnMessageReceived(lease);
        if (matchCount > 1)
        {
            obs1!.OnMessageReceived(lease);
        }
        if (matchCount > 2)
        {
            obs2!.OnMessageReceived(lease);
        }
        if (matchCount > 3)
        {
            obs3!.OnMessageReceived(lease);
        }

        if (overflow is not null)
        {
            int extraCount = matchCount - 4;
            try
            {
                for (int i = 0; i < extraCount; i++)
                {
                    overflow[i].OnMessageReceived(lease);
                }
            }
            finally
            {
                Array.Clear(overflow, 0, extraCount);
                ArrayPool<IPendingRequestObserver>.Shared.Return(overflow);
            }
        }
    }

    /// <summary>Empties the table and faults every observer that was in it. Observers run outside the lock.</summary>
    internal void DispatchDisconnect(Exception error)
    {
        if (Volatile.Read(ref _count) == 0)
        {
            return;
        }

        IPendingRequestObserver? obs0 = null;
        IPendingRequestObserver? obs1 = null;
        IPendingRequestObserver? obs2 = null;
        IPendingRequestObserver? obs3 = null;
        IPendingRequestObserver[]? overflow = null;
        int count = 0;

        lock (_lock)
        {
            if (_count == 0)
            {
                return;
            }

            IPendingRequestObserver?[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                IPendingRequestObserver? obs = slots[i];
                if (obs is null)
                {
                    continue;
                }

                slots[i] = null;
                switch (count)
                {
                    case 0:
                        obs0 = obs;
                        break;
                    case 1:
                        obs1 = obs;
                        break;
                    case 2:
                        obs2 = obs;
                        break;
                    case 3:
                        obs3 = obs;
                        break;
                    default:
                        overflow ??= ArrayPool<IPendingRequestObserver>.Shared.Rent(slots.Length);
                        overflow[count - 4] = obs;
                        break;
                }

                count++;
            }

            _ = Interlocked.Exchange(ref _count, 0);
        }

        if (count == 0)
        {
            return;
        }

        obs0!.OnDisconnected(error);
        if (count > 1)
        {
            obs1!.OnDisconnected(error);
        }
        if (count > 2)
        {
            obs2!.OnDisconnected(error);
        }
        if (count > 3)
        {
            obs3!.OnDisconnected(error);
        }

        if (overflow is not null)
        {
            int extraCount = count - 4;
            try
            {
                for (int i = 0; i < extraCount; i++)
                {
                    overflow[i].OnDisconnected(error);
                }
            }
            finally
            {
                Array.Clear(overflow, 0, extraCount);
                ArrayPool<IPendingRequestObserver>.Shared.Return(overflow);
            }
        }
    }
}
