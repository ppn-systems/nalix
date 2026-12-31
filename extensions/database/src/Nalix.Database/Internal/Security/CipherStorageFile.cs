// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Storage;
using Nalix.Environment.Memory;
using Nalix.Environment.Random;

namespace Nalix.Database.Internal.Security;

internal sealed class CipherStorageFile : IStorageFile
{
    private const int PageAadSize = EncryptedFileHeader.FileSaltSize + sizeof(long) + sizeof(int);

    private readonly IStorageFile _inner;
    private readonly CipherStorageDevice? _owner;
    private readonly bool _writable;
    private readonly bool _ownsInnerFile;
    private readonly CipherSuiteType _cipherSuite;
    private readonly int _pageSize;
    private readonly int _physicalPageSize;
    private readonly byte[] _fileSalt;
    private Bytes32 _headerKey;
    private Bytes32 _pageKey;
    private long _logicalLength;
    private uint _headerSeq;
    private uint _pageSeq;
    private long _cachedPageIndex = -1L;
    private byte[]? _cachedPlainPage;
    private int _disposed;

    public CipherStorageFile(
        IStorageFile inner,
        CipherStorageDevice? owner,
        bool writable,
        Bytes32 dek,
        CipherSuiteType defaultSuite,
        int defaultPageSize,
        bool forceInitializeNew,
        bool ownsInnerFile = true)
    {
        _inner = inner;
        _owner = owner;
        _writable = writable;
        _ownsInnerFile = ownsInnerFile;
        _fileSalt = new byte[EncryptedFileHeader.FileSaltSize];

        try
        {
            if (forceInitializeNew || (writable && inner.Length == 0L))
            {
                _cipherSuite = defaultSuite;
                _pageSize = defaultPageSize;
                _physicalPageSize = _pageSize + EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
                Csprng.Fill(_fileSalt);
                EncryptedFileHeader.DeriveFileKeys(dek, _fileSalt, out _headerKey, out _pageKey);
                _logicalLength = 0L;
                _headerSeq = 1U;
                _pageSeq = 0U;

                EncryptedFileHeader.WriteHeader(
                    _inner,
                    _cipherSuite,
                    _pageSize,
                    _fileSalt,
                    _headerKey,
                    _logicalLength,
                    _headerSeq);
            }
            else
            {
                EncryptedFileHeader.ReadHeader(
                    _inner,
                    dek,
                    out _cipherSuite,
                    out _pageSize,
                    _fileSalt,
                    out _headerKey,
                    out _pageKey,
                    out _logicalLength,
                    out _headerSeq);

                _physicalPageSize = _pageSize + EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
            }
        }
        catch
        {
            Bytes32.Wipe(ref _headerKey);
            Bytes32.Wipe(ref _pageKey);
            MemorySecurity.ZeroMemory(_fileSalt);
            throw;
        }
    }

    public long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _logicalLength;
        }
    }

    public int ReadAt(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        if (destination.IsEmpty || offset >= _logicalLength)
        {
            return 0;
        }

        int totalToRead = (int)Math.Min(destination.Length, _logicalLength - offset);
        int copied = 0;

        byte[] plainBuf = BufferLease.ByteArrayPool.Rent(_pageSize);
        try
        {
            while (copied < totalToRead)
            {
                long currentPos = offset + copied;
                long pageIndex = currentPos / _pageSize;
                int offsetInPage = (int)(currentPos % _pageSize);
                int take = Math.Min(_pageSize - offsetInPage, totalToRead - copied);

                Span<byte> plainPage = plainBuf.AsSpan(0, _pageSize);
                if (_writable && _cachedPageIndex == pageIndex && _cachedPlainPage is not null)
                {
                    _cachedPlainPage.AsSpan(0, _pageSize).CopyTo(plainPage);
                }
                else
                {
                    this.ReadAndDecryptPage(pageIndex, plainPage);
                }

                plainPage.Slice(offsetInPage, take).CopyTo(destination.Slice(copied, take));
                copied += take;
            }

            return copied;
        }
        finally
        {
            MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, _pageSize));
            BufferLease.ByteArrayPool.Return(plainBuf);
        }
    }

    public void WriteAt(long offset, ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        if (!_writable)
        {
            throw new NotSupportedException("Cannot write to a read-only encrypted storage file.");
        }

        if (source.IsEmpty)
        {
            return;
        }

        long newEnd = checked(offset + source.Length);
        long oldPageCount = this.GetPageCount(_logicalLength);
        long firstWritePage = offset / _pageSize;

        // Materialize any sparse gap pages as authenticated encrypted zero-pages.
        if (firstWritePage > oldPageCount)
        {
            this.WriteZeroPages(oldPageCount, firstWritePage);
        }

        long allocatedPages = Math.Max(oldPageCount, firstWritePage);

        byte[] plainBuf = BufferLease.ByteArrayPool.Rent(_pageSize);
        byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(_physicalPageSize);
        try
        {
            int writtenBytes = 0;
            while (writtenBytes < source.Length)
            {
                long currentPos = offset + writtenBytes;
                long pageIndex = currentPos / _pageSize;
                int offsetInPage = (int)(currentPos % _pageSize);
                int chunk = Math.Min(_pageSize - offsetInPage, source.Length - writtenBytes);

                Span<byte> plainPage = plainBuf.AsSpan(0, _pageSize);
                bool fullPageOverwrite = offsetInPage == 0 && chunk == _pageSize;

                if (!fullPageOverwrite && pageIndex < allocatedPages)
                {
                    if (_cachedPageIndex == pageIndex && _cachedPlainPage is not null)
                    {
                        _cachedPlainPage.AsSpan(0, _pageSize).CopyTo(plainPage);
                    }
                    else
                    {
                        this.ReadAndDecryptPage(pageIndex, plainPage);
                    }
                }
                else
                {
                    plainPage.Clear();
                }

                source.Slice(writtenBytes, chunk).CopyTo(plainPage.Slice(offsetInPage, chunk));
                this.EncryptAndWritePage(pageIndex, plainPage, cipherBuf.AsSpan(0, _physicalPageSize));
                this.UpdateCachedPage(pageIndex, plainPage);

                if (pageIndex >= allocatedPages)
                {
                    allocatedPages = pageIndex + 1L;
                }

                writtenBytes += chunk;
            }

            if (newEnd > _logicalLength)
            {
                this.PersistHeader(newEnd);
            }
        }
        catch
        {
            try
            {
                long validPhysicalLen = EncryptedFileHeader.FileHeaderSize + (this.GetPageCount(_logicalLength) * _physicalPageSize);
                if (_inner.Length > validPhysicalLen)
                {
                    _inner.SetLength(validPhysicalLen);
                }
            }
            catch (IOException)
            {
            }

            throw;
        }
        finally
        {
            MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, _pageSize));
            BufferLease.ByteArrayPool.Return(plainBuf);
            BufferLease.ByteArrayPool.Return(cipherBuf);
        }
    }

    public void SetLength(long length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        if (!_writable)
        {
            throw new NotSupportedException("Cannot resize a read-only encrypted storage file.");
        }

        if (length == _logicalLength)
        {
            return;
        }

        long oldPageCount = this.GetPageCount(_logicalLength);
        long newPageCount = this.GetPageCount(length);

        if (length < _logicalLength)
        {
            int tailRemainder = (int)(length % _pageSize);
            if (tailRemainder != 0 && newPageCount > 0L)
            {
                long lastPageIndex = newPageCount - 1L;
                byte[] plainBuf = BufferLease.ByteArrayPool.Rent(_pageSize);
                byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(_physicalPageSize);
                try
                {
                    Span<byte> plainPage = plainBuf.AsSpan(0, _pageSize);
                    if (_cachedPageIndex == lastPageIndex && _cachedPlainPage is not null)
                    {
                        _cachedPlainPage.AsSpan(0, _pageSize).CopyTo(plainPage);
                    }
                    else
                    {
                        this.ReadAndDecryptPage(lastPageIndex, plainPage);
                    }

                    plainPage[tailRemainder..].Clear();
                    this.EncryptAndWritePage(lastPageIndex, plainPage, cipherBuf.AsSpan(0, _physicalPageSize));
                    this.UpdateCachedPage(lastPageIndex, plainPage);
                }
                finally
                {
                    MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, _pageSize));
                    BufferLease.ByteArrayPool.Return(plainBuf);
                    BufferLease.ByteArrayPool.Return(cipherBuf);
                }
            }

            if (_cachedPageIndex >= newPageCount)
            {
                if (_cachedPlainPage is not null)
                {
                    MemorySecurity.ZeroMemory(_cachedPlainPage.AsSpan(0, _pageSize));
                }

                _cachedPageIndex = -1L;
            }

            this.PersistHeader(length);
            _inner.SetLength(checked(EncryptedFileHeader.FileHeaderSize + (newPageCount * _physicalPageSize)));
        }
        else
        {
            if (newPageCount > oldPageCount)
            {
                this.WriteZeroPages(oldPageCount, newPageCount);
            }

            this.PersistHeader(length);
        }
    }

    public void Flush(bool flushToDisk)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _inner.Flush(flushToDisk);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Bytes32.Wipe(ref _headerKey);
        Bytes32.Wipe(ref _pageKey);
        MemorySecurity.ZeroMemory(_fileSalt);

        if (_cachedPlainPage is not null)
        {
            MemorySecurity.ZeroMemory(_cachedPlainPage.AsSpan(0, _pageSize));
            BufferLease.ByteArrayPool.Return(_cachedPlainPage);
            _cachedPlainPage = null;
            _cachedPageIndex = -1L;
        }

        _owner?.NotifyFileClosed();
        if (_ownsInnerFile)
        {
            _inner.Dispose();
        }
    }

    private long GetPageCount(long logicalLength)
        => logicalLength <= 0L ? 0L : (logicalLength + _pageSize - 1L) / _pageSize;

    private void PersistHeader(long targetLogicalLength)
    {
        _headerSeq++;
        EncryptedFileHeader.WriteHeader(
            _inner,
            _cipherSuite,
            _pageSize,
            _fileSalt,
            _headerKey,
            targetLogicalLength,
            _headerSeq);
        _logicalLength = targetLogicalLength;
    }

    private void WriteZeroPages(long fromPageInclusive, long toPageExclusive)
    {
        byte[] zeroPlain = BufferLease.ByteArrayPool.Rent(_pageSize);
        byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(_physicalPageSize);
        try
        {
            Span<byte> plainPage = zeroPlain.AsSpan(0, _pageSize);
            plainPage.Clear();

            for (long p = fromPageInclusive; p < toPageExclusive; p++)
            {
                this.EncryptAndWritePage(p, plainPage, cipherBuf.AsSpan(0, _physicalPageSize));
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(zeroPlain);
            BufferLease.ByteArrayPool.Return(cipherBuf);
        }
    }

    private void ReadAndDecryptPage(long pageIndex, Span<byte> destinationPlainPage)
    {
        long physicalOffset = checked(EncryptedFileHeader.FileHeaderSize + (pageIndex * _physicalPageSize));
        byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(_physicalPageSize);
        try
        {
            Span<byte> envelope = cipherBuf.AsSpan(0, _physicalPageSize);
            int totalRead = 0;
            while (totalRead < _physicalPageSize)
            {
                int read = _inner.ReadAt(physicalOffset + totalRead, envelope[totalRead..]);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead != _physicalPageSize)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    $"Encrypted page {pageIndex} is truncated ({totalRead}/{_physicalPageSize} bytes).");
            }

            Span<byte> aad = stackalloc byte[PageAadSize];
            this.BuildPageAad(pageIndex, aad);

            if (!EnvelopeCipher.TryDecrypt(
                _pageKey.AsSpan(),
                envelope,
                destinationPlainPage,
                aad,
                _cipherSuite,
                out int written,
                out _) || written != _pageSize)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    $"Encrypted page {pageIndex} failed AEAD authentication.");
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(cipherBuf);
        }
    }

    private void EncryptAndWritePage(long pageIndex, ReadOnlySpan<byte> plainPage, Span<byte> cipherSlot)
    {
        Span<byte> aad = stackalloc byte[PageAadSize];
        this.BuildPageAad(pageIndex, aad);

        _pageSeq++;
        EnvelopeCipher.Encrypt(
            _pageKey.AsSpan(),
            plainPage,
            cipherSlot,
            aad,
            _pageSeq,
            _cipherSuite,
            out int written);

        long physicalOffset = checked(EncryptedFileHeader.FileHeaderSize + (pageIndex * _physicalPageSize));
        _inner.WriteAt(physicalOffset, cipherSlot[..written]);
    }

    private void BuildPageAad(long pageIndex, Span<byte> aad)
    {
        _fileSalt.AsSpan().CopyTo(aad[..EncryptedFileHeader.FileSaltSize]);
        BinaryPrimitives.WriteInt64LittleEndian(aad.Slice(EncryptedFileHeader.FileSaltSize, 8), pageIndex);
        BinaryPrimitives.WriteInt32LittleEndian(aad.Slice(EncryptedFileHeader.FileSaltSize + 8, 4), _pageSize);
    }

    private void UpdateCachedPage(long pageIndex, ReadOnlySpan<byte> plainPage)
    {
        _cachedPlainPage ??= BufferLease.ByteArrayPool.Rent(_pageSize);
        plainPage.CopyTo(_cachedPlainPage.AsSpan(0, _pageSize));
        _cachedPageIndex = pageIndex;
    }
}
