// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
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
    private Registration[] _slots = new Registration[8];
    private int _count;

    /// <summary>Adds <paramref name="observer"/>; it stays until <see cref="Unregister"/> or a disconnect removes it.</summary>
    internal void Register(IPendingRequestObserver observer)
    {
        Registration registration = new(observer, observer.CurrentUse);
        lock (_lock)
        {
            Registration[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].Observer is null)
                {
                    slots[i] = registration;
                    _ = Interlocked.Increment(ref _count);
                    return;
                }
            }

            int oldLen = slots.Length;
            Registration[] expanded = new Registration[oldLen * 2];
            Array.Copy(slots, expanded, oldLen);
            expanded[oldLen] = registration;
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
            Registration[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                if (ReferenceEquals(slots[i].Observer, observer))
                {
                    slots[i] = default;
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

        Batch batch = default;
        lock (_lock)
        {
            Registration[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                IPendingRequestObserver? obs = slots[i].Observer;
                if (obs is not null && (obs.OpCode == opCode || (obs.AcceptsDirective && opCode == Directive.StaticOpCode)))
                {
                    batch.Add(in slots[i], slots.Length);
                }
            }
        }

        try
        {
            for (int i = 0; i < batch.Count; i++)
            {
                batch[i].Observer!.OnMessageReceived(lease, batch[i].Use);
            }
        }
        finally
        {
            batch.Release();
        }
    }

    /// <summary>Empties the table and faults every observer that was in it. Observers run outside the lock.</summary>
    internal void DispatchDisconnect(Exception error)
    {
        if (Volatile.Read(ref _count) == 0)
        {
            return;
        }

        Batch batch = default;
        lock (_lock)
        {
            Registration[] slots = _slots;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].Observer is not null)
                {
                    batch.Add(in slots[i], slots.Length);
                    slots[i] = default;
                }
            }

            _ = Interlocked.Exchange(ref _count, 0);
        }

        try
        {
            for (int i = 0; i < batch.Count; i++)
            {
                batch[i].Observer!.OnDisconnected(error, batch[i].Use);
            }
        }
        finally
        {
            batch.Release();
        }
    }

    /// <summary>An observer and the use it registered for: the use every callback of this registration belongs to.</summary>
    private readonly struct Registration(IPendingRequestObserver observer, int use)
    {
        internal readonly IPendingRequestObserver? Observer = observer;
        internal readonly int Use = use;
    }

    /// <summary>
    /// The registrations one dispatch copies under the lock and calls after leaving it. Up to four need no array.
    /// </summary>
    private struct Batch
    {
        private Few _few;
        private Registration[]? _more;

        internal int Count { get; private set; }

        [UnscopedRef]
        internal readonly ref readonly Registration this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ref index < Few.Length ? ref _few[index] : ref _more![index - Few.Length];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Add(in Registration registration, int capacity)
        {
            int index = this.Count++;
            if (index < Few.Length)
            {
                _few[index] = registration;
            }
            else
            {
                this.AddMore(in registration, index - Few.Length, capacity);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void AddMore(in Registration registration, int index, int capacity)
        {
            _more ??= ArrayPool<Registration>.Shared.Rent(capacity);
            _more[index] = registration;
        }

        internal readonly void Release()
        {
            if (_more is not null)
            {
                Array.Clear(_more, 0, this.Count - Few.Length);
                ArrayPool<Registration>.Shared.Return(_more);
            }
        }
    }

    [InlineArray(Length)]
    private struct Few
    {
        internal const int Length = 4;

        private Registration _first;
    }
}
