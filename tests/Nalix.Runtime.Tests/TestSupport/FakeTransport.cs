// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;

namespace Nalix.Runtime.Tests.TestSupport;

internal sealed class FakeTransport : IConnection.ITransport
{
    public List<byte[]> SentMessages { get; } = [];

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public TransportFraming Framing => TransportFraming.UInt16LengthPrefixed;

    public ISequenceCounter SendSequence { get; }

    public ISequenceCounter ReceiveSequence { get; }

    public FakeTransport()
        : this(new FakeSequenceCounter(), new FakeSequenceCounter())
    {
    }

    public FakeTransport(ISequenceCounter sendSequence, ISequenceCounter receiveSequence)
    {
        this.SendSequence = sendSequence;
        this.ReceiveSequence = receiveSequence;
    }

    public uint NextSendSequence() => SendSequence.Next();

    public uint NextReceiveSequence() => ReceiveSequence.Next();

    public uint CurrentSendSequence => SendSequence.Current();

    public uint CurrentReceiveSequence => ReceiveSequence.Current();

    public void Send(ReadOnlySpan<byte> message) => SentMessages.Add(message.ToArray());

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SentMessages.Add(message.ToArray());
        }
        finally
        {
            _ = _sendLock.Release();
        }
    }

    public ValueTask SendAsyncCore(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        SentMessages.Add(message.ToArray());
        return ValueTask.CompletedTask;
    }

    public async ValueTask<IAsyncDisposable> AcquireSendLockAsync(CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new LockScope(_sendLock);
    }

    private sealed class LockScope(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        private SemaphoreSlim? _sem = semaphore;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _sem, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }

    public void BeginReceive(CancellationToken cancellationToken = default) { }

    public void UseFraming(TransportFraming framing) { }
}
