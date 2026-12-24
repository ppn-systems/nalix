// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net.Http.Headers;
using System.Security.Cryptography;
using Nalix.Environment.Memory;
using Nalix.Identity.Internal;

namespace Nalix.Identity.Tests.Internal;

public sealed class HttpPayloadBufferTests
{
    [Fact]
    public async Task ReadBounded_WhenPayloadSpansMultipleChunks_GrowsBufferAndScrubsOnDispose()
    {
        byte[] expected = new byte[10_000];
        RandomNumberGenerator.Fill(expected);
        using StreamContent content = new(new ChunkedMemoryStream(expected, chunkSize: 1024));

        using BufferLease? payload = await HttpPayloadBuffer.ReadBoundedAsync(
            content,
            maxBytes: 16 * 1024,
            zeroOnDispose: true,
            CancellationToken.None);

        Assert.NotNull(payload);
        Assert.True(payload.ZeroOnDispose);
        Assert.Equal(expected.Length, payload.Length);
        Assert.True(payload.Span.SequenceEqual(expected));
    }

    [Fact]
    public async Task ReadBounded_WhenContentLengthExceedsMaxBytes_ReturnsInvalidPayload()
    {
        byte[] data = new byte[256];
        using ByteArrayContent content = new(data);
        content.Headers.ContentLength = 256;

        using BufferLease? payload = await HttpPayloadBuffer.ReadBoundedAsync(
            content,
            maxBytes: 128,
            zeroOnDispose: false,
            CancellationToken.None);

        Assert.Null(payload);
    }

    [Fact]
    public async Task ReadBounded_WhenChunkedStreamExceedsMaxBytes_ReturnsInvalidPayload()
    {
        byte[] data = new byte[5005];
        using StreamContent content = new(new ChunkedMemoryStream(data, chunkSize: 1000));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using BufferLease? payload = await HttpPayloadBuffer.ReadBoundedAsync(
            content,
            maxBytes: 5000,
            zeroOnDispose: true,
            CancellationToken.None);

        Assert.Null(payload);
    }

    private sealed class ChunkedMemoryStream(byte[] data, int chunkSize) : Stream
    {
        private readonly byte[] _data = data;
        private readonly int _chunkSize = chunkSize;
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => this.Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int remaining = _data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(Math.Min(remaining, buffer.Length), _chunkSize);
            _data.AsSpan(_position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(this.Read(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
