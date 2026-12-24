// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Transforms;
using Nalix.Environment.Fragments;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal.Tcp;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Internal.Tcp;

/// <summary>
/// The output of a TCP session, driven through <see cref="TcpFrameSender"/> over a real loopback socket: what a send
/// that ended well promises, the order on the wire, and the bound on what is held.
/// </summary>
public sealed class TcpOutputTests
{
    private const ushort DataOpCode = 0x5A10;
    private const ushort RekeyOpCode = 0x5A11;
    private const int Senders = 6;
    private const int BodyOffset = PacketConstants.HeaderSize;

    private static readonly int[] s_sizes = [BodyOffset + 8, 200, 4000, 4096 - 2, 4096 - 1, 4096, 5000, 40_000];

    [Fact]
    public async Task SendAsync_WhenManySendersMeetAPausingPeer_DeliversEverySendThatEndedWellExactlyOnceInOrder()
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        await using Link link = await Link.OpenAsync(peer, compression: true, deadline.Token);
        Random random = new(20261224);

        for (int round = 0; round < 6; round++)
        {
            // Read freely: frames of every kind from several callers at once, most of them not awaited one by one.
            link.Resume();
            await Task.WhenAll(Enumerable.Range(0, Senders).Select(caller => Task.Run(() => link.SendManyAsync(
                caller, 30, new Random((round * 100) + caller), ct: default), deadline.Token)));

            // Stop reading until the writer is stuck: nobody else can become the writer before the peer reads again,
            // so cancelling what is sent from here on never cuts a write in half.
            link.Pause();
            Task<bool> stuck = await link.FillUntilStuckAsync(deadline.Token);

            List<CancellationTokenSource> tokens = [];
            List<Task> batch = [];
            for (int caller = 0; caller < Senders; caller++)
            {
                CancellationTokenSource token = new();
                tokens.Add(token);
                batch.Add(link.SendManyAsync(caller, 12, new Random(random.Next()), token.Token));
            }

            foreach (CancellationTokenSource token in tokens.OrderBy(_ => random.Next()).Take(Senders / 2))
            {
                await token.CancelAsync();
            }

            link.Resume();
            Assert.True(await stuck.WaitAsync(deadline.Token));
            await Task.WhenAll(batch).WaitAsync(deadline.Token);
            tokens.ForEach(static t => t.Dispose());
        }

        await link.AssertDeliveredAsync(deadline.Token);
    }

    [Fact]
    public async Task SendThenAsync_WhenKeySwitchesUnderLoad_EveryFrameDecryptsWithTheKeyOfItsPlace()
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        await using Link link = await Link.OpenAsync(peer, compression: false, deadline.Token);
        using CancellationTokenSource stop = new();
        link.Resume();

        Task[] load = [.. Enumerable.Range(0, Senders).Select(caller => Task.Run(async () =>
        {
            Random random = new(caller);
            while (!stop.IsCancellationRequested)
            {
                await link.SendManyAsync(caller, 8, random, ct: default, encryptAll: true);
            }
        }, deadline.Token))];

        for (int i = 0; i < 40; i++)
        {
            Assert.True(await link.RekeyAsync(deadline.Token));
        }

        await stop.CancelAsync();
        await Task.WhenAll(load).WaitAsync(deadline.Token);
        await link.AssertDeliveredAsync(deadline.Token);
        Assert.Equal(40, link.KeySwitchesSeen);
    }

    [Fact]
    public async Task SendAsync_WhenPeerStopsReading_HoldsNoMoreThanItsLimitAndAWaitingSendCanBeCancelled()
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        await using Link link = await Link.OpenAsync(peer, compression: false, deadline.Token);
        link.Pause();
        Task<bool> stuck = await link.FillUntilStuckAsync(deadline.Token);

        using CancellationTokenSource waiting = new();
        using CancellationTokenSource queued = new();
        List<Task<bool>> accepted = [];
        Task<bool> forRoom;
        while (true)
        {
            forRoom = link.SendOneAsync(caller: 1, size: 4000, encrypt: false, waiting.Token);
            if (!forRoom.IsCompleted)
            {
                break;
            }

            accepted.Add(forRoom);
        }

        Task<bool> forLock = link.SendOneAsync(caller: 2, size: 100, encrypt: false, queued.Token);
        int held = link.Sender.HeldBytes;

        // The one at the lock first: once the one ahead of it gives up, it would get its turn.
        await queued.CancelAsync();
        Assert.False(await forLock.WaitAsync(deadline.Token));
        await waiting.CancelAsync();

        Assert.InRange(held, TcpOutput.Capacity - 4096, TcpOutput.Capacity);
        Assert.False(await forRoom.WaitAsync(deadline.Token));
        Assert.False(stuck.IsCompleted);
        Assert.Empty(link.Errors);

        link.Resume();
        Assert.True(await stuck.WaitAsync(deadline.Token));
        Assert.DoesNotContain(false, await Task.WhenAll(accepted));
        Assert.True(await link.SendOneAsync(caller: 1, size: 100, encrypt: false, ct: default));
        await link.AssertDeliveredAsync(deadline.Token);
    }

    [Fact]
    public async Task SendAsync_WhenWriteOfHeldFramesFails_ReportsItOnceWithItsSocket()
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        await using Link link = await Link.OpenAsync(peer, compression: false, deadline.Token);
        link.Pause();
        Task<bool> stuck = await link.FillUntilStuckAsync(deadline.Token);
        while (link.Sender.HeldBytes < TcpOutput.Capacity - 4096)
        {
            Assert.True(await link.SendOneAsync(caller: 1, size: 4000, encrypt: false, ct: default));
        }

        // Read just far enough for the stuck frame to leave; what was held is then being written, and stays stuck.
        while (!stuck.IsCompleted)
        {
            _ = await FramePeer.ReadFrameAsync(link.Server, deadline.Token);
        }

        link.Server.LingerState = new LingerOption(true, 0);
        link.Server.Close();

        (Exception _, Socket? socket) = await link.FirstError.WaitAsync(deadline.Token);
        Assert.Same(link.Current, socket);

        // The output is free again: a later send finds the socket broken and says so, rather than waiting or being held.
        Assert.False(await link.SendOneAsync(caller: 1, size: 100, encrypt: false, ct: default).WaitAsync(deadline.Token));
        Assert.Equal(0, link.Sender.HeldBytes);
        _ = Assert.Single(link.Errors);
    }

    public enum LongSend
    {
        Frame,
        Fragments,
        Rekey
    }

    [Theory]
    [InlineData(LongSend.Frame)]
    [InlineData(LongSend.Fragments)]
    [InlineData(LongSend.Rekey)]
    public async Task SendAsync_WhenItsSocketIsReplacedWhileItWaitsForTheOutput_WritesNothingToTheNewOne(LongSend kind)
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        await using Link link = await Link.OpenAsync(peer, compression: false, deadline.Token);
        (Socket next, Socket nextPeer) = await peer.ConnectAsync(deadline.Token);
        link.Pause();
        Task<bool> stuck = await link.FillUntilStuckAsync(deadline.Token);

        bool switched = false;
        Task<bool> waiting = kind switch
        {
            LongSend.Rekey => link.SendRekeyAsync(() => switched = true, deadline.Token),
            _ => link.Sender.SendAsync(new byte[kind == LongSend.Frame ? 8192 : 40_000], encrypt: false, deadline.Token)
        };

        // A session that reconnects from its OnDisconnected has the new socket in place before the report returns.
        link.OnFailure = () => link.Current = next;
        link.Server.LingerState = new LingerOption(true, 0);
        link.Server.Close();

        Assert.False(await waiting.WaitAsync(deadline.Token));
        Assert.False(await stuck.WaitAsync(deadline.Token));
        Assert.False(switched);

        byte[] after = [1, 2, 3];
        Assert.True(await link.Sender.SendAsync(after, encrypt: false, deadline.Token));
        Assert.Equal(after, await FramePeer.ReadFrameAsync(nextPeer, deadline.Token));
        Assert.Equal(0, nextPeer.Available);
    }

    [Theory]
    [InlineData(LongSend.Frame)]
    [InlineData(LongSend.Fragments)]
    [InlineData(LongSend.Rekey)]
    public async Task SendAsync_WhenAnotherSocketAppearsWhileItWaitsForTheOutput_WritesToTheOneItWasEncryptedFor(LongSend kind)
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        await using Link link = await Link.OpenAsync(peer, compression: false, deadline.Token);
        (Socket next, Socket nextPeer) = await peer.ConnectAsync(deadline.Token);
        link.Pause();
        Task<bool> stuck = await link.FillUntilStuckAsync(deadline.Token);
        Task<bool> waiting = kind switch
        {
            LongSend.Rekey => link.SendRekeyAsync(static () => { }, deadline.Token),
            _ => link.Sender.SendAsync(new byte[kind == LongSend.Frame ? 8192 : 40_000], encrypt: false, deadline.Token)
        };

        // The old socket is still healthy: only what the sender is told to write to has changed.
        link.Current = next;
        byte[]? frame;
        do
        {
            frame = await FramePeer.ReadFrameAsync(link.Server, deadline.Token);
            Assert.NotNull(frame);
        }
        while (!IsTheEndOf(kind, frame));

        Assert.True(await stuck.WaitAsync(deadline.Token));
        Assert.True(await waiting.WaitAsync(deadline.Token));
        Assert.Equal(0, nextPeer.Available);
    }

    private static CancellationTokenSource Deadline()
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(60));
        return source;
    }

    private static bool IsTheEndOf(LongSend kind, byte[] frame) => kind switch
    {
        LongSend.Frame => frame.Length == 8192,
        LongSend.Fragments => FragmentAssembler.IsFragmentedFrame(frame, out FragmentHeader header) && header.IsLast,
        _ => BinaryPrimitives.ReadUInt16LittleEndian(frame) == RekeyOpCode
    };

    /// <summary>A sender, the peer that reads what it writes, and the record of what each caller was told.</summary>
    private sealed class Link : IAsyncDisposable
    {
        private readonly SessionState _state = new();
        private readonly List<Bytes32> _keys = [new(RandomNumberGenerator.GetBytes(32))];
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _gate = new();
        private readonly Dictionary<int, List<(int Index, Task<bool> Sent)>> _sends = [];
        private readonly Dictionary<int, List<int>> _received = [];
        private readonly TransportOptions _options;
        private readonly List<(Exception Error, Socket? Socket)> _errors = [];
        private readonly TaskCompletionSource<(Exception, Socket?)> _firstError = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _readLoop = Task.CompletedTask;
        private readonly TaskCompletionSource _markerSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _markers;
        private int _emptySent;
        private int _emptyReceived;

        private Link(Socket client, Socket server, bool compression)
        {
            this.Current = client;
            this.Server = server;
            _options = new TransportOptions { CompressionEnabled = compression, CompressionThreshold = 128 };
            _state.Secret = _keys[0];
            this.Sender = new TcpFrameSender(() => this.Current, _options, _state, (error, socket) =>
            {
                lock (_gate)
                {
                    _errors.Add((error, socket));
                }

                this.OnFailure?.Invoke();
                _ = _firstError.TrySetResult((error, socket));
            });
        }

        /// <summary>The socket the sender is told to write to.</summary>
        public Socket Current { get; set; }

        /// <summary>Runs inside the report of a failed write, as a session's handlers do.</summary>
        public Action? OnFailure { get; set; }

        public Socket Server { get; }

        public TcpFrameSender Sender { get; }

        public int KeySwitchesSeen { get; private set; }

        public Task<(Exception, Socket?)> FirstError => _firstError.Task;

        public IReadOnlyList<(Exception Error, Socket? Socket)> Errors
        {
            get
            {
                lock (_gate)
                {
                    return [.. _errors];
                }
            }
        }

        public static async Task<Link> OpenAsync(FramePeer peer, bool compression, CancellationToken ct)
        {
            (Socket client, Socket server) = await peer.ConnectAsync(ct);
            return new Link(client, server, compression);
        }

        /// <summary>Starts the reading peer, which reads a burst of frames and then lets others run.</summary>
        public void Resume()
        {
            if (_readLoop.IsCompleted)
            {
                _readLoop = Task.Run(this.ReadAsync);
            }

            _ = _reading.TrySetResult();
        }

        public void Pause()
        {
            if (_reading.Task.IsCompleted)
            {
                _reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        /// <summary>
        /// Sends until one send stays pending with the socket full, then holds half the output behind it, and returns
        /// that send. With so much held, whoever writes cannot finish before the peer reads again.
        /// </summary>
        public async Task<Task<bool>> FillUntilStuckAsync(CancellationToken ct)
        {
            Task<bool> stuck;
            while (true)
            {
                stuck = this.SendOneAsync(caller: 0, size: 4000, encrypt: false, ct: default);
                while (!stuck.IsCompleted
                    && (this.Current.Poll(0, SelectMode.SelectWrite)
                        || SpinWait.SpinUntil(() => stuck.IsCompleted || this.Current.Poll(0, SelectMode.SelectWrite), 200)))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                }

                if (!stuck.IsCompleted)
                {
                    break;
                }

                Assert.True(await stuck);
            }

            while (this.Sender.HeldBytes < TcpOutput.Capacity / 2)
            {
                Task<bool> more = this.SendOneAsync(caller: 0, size: 4000, encrypt: false, ct: default);
                if (!more.IsCompleted)
                {
                    stuck = more;
                }
            }

            return stuck;
        }

        public Task<bool> SendOneAsync(int caller, int size, bool encrypt, CancellationToken ct)
        {
            List<(int, Task<bool>)> sends;
            lock (_gate)
            {
                if (!_sends.TryGetValue(caller, out sends!))
                {
                    _sends[caller] = sends = [];
                }
            }

            int index = sends.Count;
            Task<bool> sent = this.Sender.SendAsync(Payload(DataOpCode, caller, index, size), encrypt, ct);
            sends.Add((index, sent));
            return sent;
        }

        /// <summary>Sends frames of random size and kind for one caller, awaiting only some of them.</summary>
        public async Task SendManyAsync(int caller, int count, Random random, CancellationToken ct, bool encryptAll = false)
        {
            List<Task<bool>> pending = [];
            for (int i = 0; i < count; i++)
            {
                int size = s_sizes[random.Next(s_sizes.Length)];
                Task<bool> send;
                if (!encryptAll && random.Next(12) == 0)
                {
                    // An empty payload carries no identity, so it is only counted, apart from the callers.
                    send = this.Sender.SendAsync(ReadOnlyMemory<byte>.Empty, encrypt: false, ct);
                    pending.Add(this.CountEmptyAsync(send));
                }
                else
                {
                    send = this.SendOneAsync(caller, size, encryptAll || random.Next(2) == 0, ct);
                    pending.Add(send);
                }

                if (random.Next(3) == 0)
                {
                    _ = await send;
                }
            }

            _ = await Task.WhenAll(pending);
        }

        public Task<bool> RekeyAsync(CancellationToken ct)
        {
            Bytes32 next = new(RandomNumberGenerator.GetBytes(32));
            lock (_gate)
            {
                _keys.Add(next);
            }

            return this.SendRekeyAsync(() => _state.Secret = next, ct);
        }

        /// <summary>Sends the rekey marker, short enough for the output, but written the way a rekey is.</summary>
        public Task<bool> SendRekeyAsync(Action afterWrite, CancellationToken ct)
            => this.Sender.SendThenAsync(BufferLease.CopyFrom(Payload(RekeyOpCode, 0, 0, BodyOffset + 8)), encrypt: true, afterWrite, ct);

        /// <summary>
        /// Writes a marker, waits for the peer to read it, and compares what arrived with what the callers were told.
        /// </summary>
        public async Task AssertDeliveredAsync(CancellationToken ct)
        {
            this.Resume();
            Assert.True(await this.Sender.SendAsync(Payload(DataOpCode, -1, 0, 5000), encrypt: false, ct));
            await _markerSeen.Task.WaitAsync(ct);
            Assert.Empty(this.Errors);

            foreach ((int caller, List<(int Index, Task<bool> Sent)> sends) in _sends)
            {
                List<int> expected = [];
                foreach ((int index, Task<bool> sent) in sends)
                {
                    if (await sent)
                    {
                        expected.Add(index);
                    }
                }

                // Exactly the sends that ended well, each once, in the order they were made.
                Assert.Equal(expected, _received.GetValueOrDefault(caller) ?? []);
            }

            Assert.Equal(_emptySent, _emptyReceived);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            this.Sender.Dispose();
            await _readLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }

        private async Task<bool> CountEmptyAsync(Task<bool> send)
        {
            bool sent = await send;
            if (sent)
            {
                _ = Interlocked.Increment(ref _emptySent);
            }

            return sent;
        }

        private async Task ReadAsync()
        {
            using FragmentAssembler assembler = new();
            Random random = new(7);
            uint lastSequence = 0;
            try
            {
                while (true)
                {
                    await _reading.Task.WaitAsync(_stop.Token);
                    for (int burst = random.Next(1, 20); burst > 0 && _reading.Task.IsCompleted; burst--)
                    {
                        byte[]? frame = await FramePeer.ReadFrameAsync(this.Server, _stop.Token);
                        if (frame is null)
                        {
                            return;
                        }

                        if (frame.Length == 0)
                        {
                            _ = Interlocked.Increment(ref _emptyReceived);
                            continue;
                        }

                        if (FragmentAssembler.IsFragmentedFrame(frame, out FragmentHeader header))
                        {
                            if (assembler.Add(header, frame.AsSpan(FragmentHeader.WireSize), out _) is not { } whole)
                            {
                                continue;
                            }

                            frame = whole.Span.ToArray();
                            whole.Lease.Dispose();
                        }

                        this.Accept(frame, ref lastSequence);
                    }

                    await Task.Yield();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SocketException)
            {
                _ = _markerSeen.TrySetException(ex);
            }
        }

        private void Accept(byte[] frame, ref uint lastSequence)
        {
            IBufferLease original = BufferLease.CopyFrom(frame);
            IBufferLease lease = original;
            try
            {
                Bytes32 key;
                lock (_gate)
                {
                    key = _keys[_markers];
                }

                FramePipeline.ProcessInbound(ref lease, key.AsSpan(), _options.Algorithm, out uint? sequence);
                if (sequence is { } number)
                {
                    Assert.True(number > lastSequence, $"sequence {number} after {lastSequence}");
                    lastSequence = number;
                }

                ReadOnlySpan<byte> payload = lease.Span;
                ushort opCode = BinaryPrimitives.ReadUInt16LittleEndian(payload);
                int caller = BinaryPrimitives.ReadInt32LittleEndian(payload[BodyOffset..]);
                int index = BinaryPrimitives.ReadInt32LittleEndian(payload[(BodyOffset + 4)..]);

                Assert.Equal(Payload(opCode, caller, index, payload.Length).AsSpan(BodyOffset).ToArray(), payload[BodyOffset..].ToArray());

                if (opCode == RekeyOpCode)
                {
                    _markers++;
                    this.KeySwitchesSeen++;
                }
                else if (caller < 0)
                {
                    _ = _markerSeen.TrySetResult();
                }
                else
                {
                    if (!_received.TryGetValue(caller, out List<int>? indexes))
                    {
                        _received[caller] = indexes = [];
                    }

                    indexes.Add(index);
                }
            }
            finally
            {
                if (!ReferenceEquals(lease, original))
                {
                    lease.Dispose();
                }

                original.Dispose();
            }
        }

        // Every other frame of a caller compresses; the others do not.
        private static byte[] Payload(ushort opCode, int caller, int index, int size)
        {
            byte[] payload = new byte[size];
            BinaryPrimitives.WriteUInt16LittleEndian(payload, opCode);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(BodyOffset), caller);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(BodyOffset + 4), index);

            Span<byte> filler = payload.AsSpan(BodyOffset + 8);
            if ((index & 1) == 0)
            {
                filler.Fill((byte)(caller + index));
            }
            else
            {
                new Random((caller * 100_003) + index).NextBytes(filler);
            }

            return payload;
        }
    }
}
