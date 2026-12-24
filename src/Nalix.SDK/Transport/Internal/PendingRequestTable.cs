// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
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

    // One entry per slot in each array. The keys are kept apart from the observers so that a dispatch can skip who waits
    // for another number without a call to it: N replies to N requests would otherwise cost N * N calls.
    private IPendingRequestObserver?[] _observers = new IPendingRequestObserver?[8];
    private uint[] _replyKeys = new uint[8];  // opcode and expected sequence id of the awaited reply
    private uint[] _rejectKeys = new uint[8]; // the directive that would reject the request, or NoReject
    private int[] _uses = new int[8];         // the use each observer registered in
    private int[] _freeSlots = new int[8];
    private int _freeCount;
    private int _end; // no slot at or beyond this index is in use
    private int _count;

    private const uint NoReject = 0;

    /// <summary>Adds <paramref name="observer"/>; it stays until <see cref="Unregister"/> or a disconnect removes it.</summary>
    internal void Register(IPendingRequestObserver observer)
    {
        ushort opCode = observer.OpCode;
        int use = observer.CurrentUse;
        ushort rejectId = observer.RejectSequenceId;
        uint replyKey = Key(opCode, observer.ExpectedSequenceId);

        // A request whose reply is a directive sees every directive it waits for as a reply.
        uint rejectKey = rejectId == 0 || opCode == Directive.StaticOpCode ? NoReject : Key(Directive.StaticOpCode, rejectId);

        lock (_lock)
        {
            if (_freeCount == 0 && _end == _observers.Length)
            {
                this.Grow();
            }

            int slot = _freeCount > 0 ? _freeSlots[--_freeCount] : _end++;
            _observers[slot] = observer;
            _uses[slot] = use;
            _replyKeys[slot] = replyKey;
            _rejectKeys[slot] = rejectKey;
            observer.Slot = slot;
            Volatile.Write(ref _count, _count + 1); // written under the lock only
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
            // A disconnect may have emptied the slot since, and another request taken it.
            int slot = observer.Slot;
            if (slot >= _end || !ReferenceEquals(_observers[slot], observer))
            {
                return;
            }

            _observers[slot] = null;
            _rejectKeys[slot] = NoReject;
            _freeSlots[_freeCount++] = slot;
            Volatile.Write(ref _count, _count - 1);

            if (_count == 0)
            {
                // Start over, so a dispatch does not search the slots a past burst has used.
                _end = 0;
                _freeCount = 0;
            }
        }
    }

    /// <summary>
    /// Hands <paramref name="lease"/> to every observer that may be waiting for it. Observers run outside the lock.
    /// </summary>
    internal void DispatchMessage([Borrowed] IBufferLease lease)
    {
        if (Volatile.Read(ref _count) == 0 || lease.Length < PacketConstants.HeaderSize)
        {
            return;
        }

        ref readonly PacketHeader header = ref lease.Span.AsHeaderRef();
        ushort opCode = header.OpCode;
        ushort sequenceId = header.SequenceId;
        Matches matches = default;

        lock (_lock)
        {
            // Those waiting for this number, and those that take any reply of the opcode (they match by predicate).
            this.Collect(ref matches, _replyKeys, Key(opCode, sequenceId), Key(opCode, 0));

            if (opCode == Directive.StaticOpCode && sequenceId != 0)
            {
                uint rejectKey = Key(opCode, sequenceId);
                this.Collect(ref matches, _rejectKeys, rejectKey, rejectKey);
            }
        }

        if (matches.Count == 0)
        {
            return;
        }

        try
        {
            for (int i = 0; i < matches.Count; i++)
            {
                (IPendingRequestObserver observer, int use) = matches[i];
                observer.OnMessageReceived(lease, use);
            }
        }
        finally
        {
            matches.Release();
        }
    }

    /// <summary>Empties the table and faults every observer that was in it. Observers run outside the lock.</summary>
    internal void DispatchDisconnect(Exception error)
    {
        if (Volatile.Read(ref _count) == 0)
        {
            return;
        }

        Matches matches = default;

        lock (_lock)
        {
            for (int i = 0; i < _end; i++)
            {
                if (_observers[i] is { } observer)
                {
                    matches.Add(observer, _uses[i], _end);
                }
            }

            Array.Clear(_observers, 0, _end);
            Array.Clear(_rejectKeys, 0, _end);
            _end = 0;
            _freeCount = 0;
            Volatile.Write(ref _count, 0);
        }

        try
        {
            for (int i = 0; i < matches.Count; i++)
            {
                (IPendingRequestObserver observer, int use) = matches[i];
                observer.OnDisconnected(error, use);
            }
        }
        finally
        {
            matches.Release();
        }
    }

    private static uint Key(ushort opCode, ushort sequenceId) => ((uint)opCode << 16) | sequenceId;

    // Under the lock: adds the observers of the slots whose key is one of the two.
    private void Collect(ref Matches matches, uint[] keys, uint first, uint second)
    {
        for (int i = 0; i < _end; i++)
        {
            // An unused slot keeps its old reply key.
            if ((keys[i] == first || keys[i] == second) && _observers[i] is { } observer)
            {
                matches.Add(observer, _uses[i], _end);
            }
        }
    }

    private void Grow()
    {
        int size = _observers.Length * 2;
        Array.Resize(ref _observers, size);
        Array.Resize(ref _uses, size);
        Array.Resize(ref _replyKeys, size);
        Array.Resize(ref _rejectKeys, size);
        Array.Resize(ref _freeSlots, size);
    }

    /// <summary>
    /// The observers one dispatch calls, each with the use it registered in. Up to four are held inline; more go into a
    /// rented array.
    /// </summary>
    private struct Matches
    {
        private const int InlineCount = 4;

        private Inline _inline;
        private (IPendingRequestObserver Observer, int Use)[]? _rented;

        internal int Count { get; private set; }

        internal readonly (IPendingRequestObserver Observer, int Use) this[int index]
            => index < InlineCount ? _inline[index] : _rented![index - InlineCount];

        internal void Add(IPendingRequestObserver observer, int use, int capacity)
        {
            if (this.Count < InlineCount)
            {
                _inline[this.Count] = (observer, use);
            }
            else
            {
                _rented ??= ArrayPool<(IPendingRequestObserver, int)>.Shared.Rent(capacity);
                _rented[this.Count - InlineCount] = (observer, use);
            }

            this.Count++;
        }

        internal readonly void Release()
        {
            if (_rented is not null)
            {
                Array.Clear(_rented, 0, this.Count - InlineCount);
                ArrayPool<(IPendingRequestObserver, int)>.Shared.Return(_rented);
            }
        }

        [InlineArray(InlineCount)]
        private struct Inline
        {
            private (IPendingRequestObserver Observer, int Use) _first;
        }
    }
}
