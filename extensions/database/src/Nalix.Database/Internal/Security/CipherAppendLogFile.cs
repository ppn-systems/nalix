// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Storage;
using Nalix.Environment.Memory;
using Nalix.Environment.Random;

namespace Nalix.Database.Internal.Security;

/// <summary>
/// Append-only AEAD log file (<c>"NLXA"</c>) used for <c>wal_*.seg</c> under <see cref="CipherStorageDevice"/>.
/// Writes an immutable header once, in two copies, and seals each appended write as an independent AEAD record.
/// <para>
/// Bytes that no longer authenticate are a hole in the log: everything around them stays readable at its original offset.
/// This layer cannot tell a torn end from damage, or damage that matters from damage that a snapshot covers, because it does
/// not know the commits; the write-ahead log decides that with its own frame checksums (<see cref="ReadsDamageAsZeros"/>).
/// Every other reader gets an authentication failure when it touches a hole.
/// </para>
/// </summary>
internal sealed partial class CipherAppendLogFile : IStorageFile
{
    public const int AppendHeaderSize = 2 * HeaderCopySize;
    private const int HeaderCopySize = 96;
    private const int PrefixSize = 24;
    private const int HeaderPlaintextSize = 16;
    private const int RecordPrefixSize = 20;
    private const int RecordAadSize = EncryptedFileHeader.FileSaltSize + RecordPrefixSize;
    private const byte FormatVersion = 3;

    private static ReadOnlySpan<byte> AppendMagic => "NLXA"u8;
    private static ReadOnlySpan<byte> RecordMagic => "NLXR"u8;
    private static ReadOnlySpan<byte> HeaderCanary => "NLXALOG3"u8;

    private readonly struct AppendRecord(long logicalOffset, long physicalOffset, long plainLength, long physicalLength, bool isHole = false)
    {
        public long LogicalOffset { get; } = logicalOffset;
        public long PhysicalOffset { get; } = physicalOffset;
        public long PlainLength { get; } = plainLength;
        public long PhysicalLength { get; } = physicalLength;

        /// <summary>Gets a value indicating whether the bytes at this position do not authenticate.</summary>
        public bool IsHole { get; } = isHole;
    }

    private readonly IStorageFile _inner;
    private readonly CipherStorageDevice? _owner;
    private readonly bool _writable;
    private readonly bool _ownsInnerFile;
    private readonly CipherSuiteType _cipherSuite;
    private readonly int _envelopeOverhead;
    private readonly byte[] _fileSalt;
    private readonly List<AppendRecord> _records = [];
    private Bytes32 _headerKey;
    private Bytes32 _pageKey;
    private long _logicalLength;
    private long _physicalLength;
    private uint _recordSeq;
    private int _cachedRecordIndex = -1;
    private byte[]? _cachedPlainBuf;
    private int _disposed;

    public CipherAppendLogFile(
        IStorageFile inner,
        CipherStorageDevice? owner,
        bool writable,
        Bytes32 dek,
        CipherSuiteType defaultSuite,
        bool forceInitializeNew,
        bool ownsInnerFile = true,
        ulong lastLsnWhenCopied = 0UL)
    {
        _inner = inner;
        _owner = owner;
        _writable = writable;
        _ownsInnerFile = ownsInnerFile;
        _fileSalt = new byte[EncryptedFileHeader.FileSaltSize];

        try
        {
            if (forceInitializeNew)
            {
                _cipherSuite = defaultSuite;
                _envelopeOverhead = EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
                this.LastLsnWhenCopied = lastLsnWhenCopied;
                this.InitializeNewHeader(dek);
            }
            else if (inner.Length <= AppendHeaderSize || StorageFileIO.IsAllZero(inner))
            {
                // The write that created the file did not finish, or nothing was written behind it: even when a cut left
                // only parts of the header, no data can be lost. Derive fresh keys now so the header
                // written by the first append is sealed under a random salt. Zeros behind the place of the header are
                // exposed as a hole, because only the log knows how much the creation of a segment writes.
                _cipherSuite = defaultSuite;
                _envelopeOverhead = EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
                Csprng.Fill(_fileSalt);
                EncryptedFileHeader.DeriveFileKeys(dek, _fileSalt, out _headerKey, out _pageKey);
                this.IsUnwritten = true;
                if (inner.Length > AppendHeaderSize)
                {
                    this.AddTrailingHole(AppendHeaderSize, inner.Length);
                }
            }
            else
            {
                ReadHeader(_inner, dek, _fileSalt, out _cipherSuite, out _headerKey, out _pageKey, out ulong lastLsn);
                this.LastLsnWhenCopied = lastLsn;
                _envelopeOverhead = EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
                this.ScanRecords();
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

    public static bool HasAppendMagic(ReadOnlySpan<byte> magic)
        => magic.Length >= 4 && EncryptionKeyGuards.ConstantTimeEquals(magic[..4], AppendMagic);

    public static bool TryValidateWithDek(IStorageDevice inner, string relativePath, Bytes32 dek)
    {
        Bytes32 headerKey = default;
        Bytes32 pageKey = default;
        Span<byte> fileSalt = stackalloc byte[EncryptedFileHeader.FileSaltSize];
        try
        {
            using IStorageFile file = inner.OpenFile(relativePath, writable: false);
            if (file.Length < AppendHeaderSize)
            {
                return false;
            }

            ReadHeader(file, dek, fileSalt, out _, out headerKey, out pageKey, out _);
            return true;
        }
        catch (Exception ex) when (ex is DatabaseEncryptionException or IOException)
        {
            return false;
        }
        finally
        {
            Bytes32.Wipe(ref headerKey);
            Bytes32.Wipe(ref pageKey);
            MemorySecurity.ZeroMemory(fileSalt);
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether damaged bytes read as zeros instead of failing the read. Only for log
    /// recovery, whose frame checksums never accept zeros as data.
    /// </summary>
    public bool ReadsDamageAsZeros { get; set; }

    /// <summary>Gets a value indicating whether the file was opened with nothing behind its header, or all zero.</summary>
    public bool IsUnwritten { get; }

    /// <summary>
    /// Gets the last commit that the log held when the file was written as a whole by a re-encryption, or zero. Such a file
    /// was complete on the disk before it was used, so a missing end up to that commit is damage and not a torn write.
    /// </summary>
    public ulong LastLsnWhenCopied { get; private set; }

    /// <summary>Gets the bytes that one append adds to the file in excess of its plaintext.</summary>
    public int RecordOverhead => RecordPrefixSize + _envelopeOverhead;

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
        int recordIndex = this.FindRecordIndex(offset);
        int copied = 0;

        while (copied < totalToRead && recordIndex < _records.Count)
        {
            AppendRecord rec = _records[recordIndex];
            long offsetInRecord = offset + copied - rec.LogicalOffset;
            int take = (int)Math.Min(rec.PlainLength - offsetInRecord, totalToRead - copied);
            Span<byte> target = destination.Slice(copied, take);
            if (rec.IsHole && this.ReadsDamageAsZeros)
            {
                target.Clear();
            }
            else
            {
                this.GetOrDecryptRecord(recordIndex, rec).Slice((int)offsetInRecord, take).CopyTo(target);
            }

            copied += take;
            recordIndex++;
        }

        return copied;
    }

    public void WriteAt(long offset, ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        if (!_writable)
        {
            throw new NotSupportedException("Cannot write to a read-only encrypted WAL file.");
        }

        if (offset != _logicalLength)
        {
            throw new NotSupportedException(
                $"Append-only encrypted WAL requires sequential writes at EOF (expected offset {_logicalLength}, got {offset}).");
        }

        if (source.IsEmpty)
        {
            return;
        }

        if (_physicalLength == 0L)
        {
            this.InitializeNewHeaderStaticKey();
        }

        int totalPhysLen = checked(RecordPrefixSize + source.Length + _envelopeOverhead);
        byte[] recordBuf = BufferLease.ByteArrayPool.Rent(totalPhysLen);
        try
        {
            Span<byte> dst = recordBuf.AsSpan(0, totalPhysLen);
            int actualPhysLen = this.SealRecord(dst, offset, source);
            try
            {
                _inner.WriteAt(_physicalLength, dst[..actualPhysLen]);
            }
            catch
            {
                try
                {
                    if (_inner.Length != _physicalLength)
                    {
                        _inner.SetLength(_physicalLength);
                    }
                }
                catch (IOException)
                {
                }

                throw;
            }

            _records.Add(new AppendRecord(offset, _physicalLength, source.Length, actualPhysLen));
            _logicalLength = checked(offset + source.Length);
            _physicalLength = checked(_physicalLength + actualPhysLen);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(recordBuf);
        }
    }

    public void SetLength(long length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        if (!_writable)
        {
            throw new NotSupportedException("Cannot resize a read-only encrypted WAL file.");
        }

        if (length == _logicalLength)
        {
            if (_inner.Length != _physicalLength)
            {
                _inner.SetLength(_physicalLength);
            }

            return;
        }

        if (length > _logicalLength)
        {
            throw new NotSupportedException("Append-only encrypted WAL does not support extending length via SetLength.");
        }

        this.InvalidateCache();

        if (length == 0L)
        {
            // The next append writes a new header; the one in the file, if any, may be damaged.
            _records.Clear();
            _logicalLength = 0L;
            _physicalLength = 0L;
            this.LastLsnWhenCopied = 0UL;
            _inner.SetLength(0L);
            return;
        }

        int keepCount = 0;
        while (keepCount < _records.Count &&
               _records[keepCount].LogicalOffset + _records[keepCount].PlainLength <= length)
        {
            keepCount++;
        }

        long boundaryLogicalEnd = keepCount > 0
            ? _records[keepCount - 1].LogicalOffset + _records[keepCount - 1].PlainLength
            : 0L;

        if (boundaryLogicalEnd == length)
        {
            _records.RemoveRange(keepCount, _records.Count - keepCount);
            _logicalLength = length;
            _physicalLength = keepCount > 0
                ? _records[keepCount - 1].PhysicalOffset + _records[keepCount - 1].PhysicalLength
                : AppendHeaderSize;
            _inner.SetLength(_physicalLength);
            return;
        }

        // Mid-record truncation: re-seal the prefix of the boundary record.
        AppendRecord splitRec = _records[keepCount];
        int prefixLen = checked((int)(length - splitRec.LogicalOffset));
        byte[] prefixCopy = BufferLease.ByteArrayPool.Rent(prefixLen);
        byte[] newRecordBuf = BufferLease.ByteArrayPool.Rent(RecordPrefixSize + prefixLen + _envelopeOverhead);
        try
        {
            Span<byte> plainRecord = this.GetOrDecryptRecord(keepCount, splitRec);
            plainRecord[..prefixLen].CopyTo(prefixCopy.AsSpan(0, prefixLen));
            this.InvalidateCache();

            Span<byte> dst = newRecordBuf.AsSpan(0, RecordPrefixSize + prefixLen + _envelopeOverhead);
            int newPhysLen = this.SealRecord(dst, splitRec.LogicalOffset, prefixCopy.AsSpan(0, prefixLen));
            _inner.WriteAt(splitRec.PhysicalOffset, dst[..newPhysLen]);

            _records.RemoveRange(keepCount, _records.Count - keepCount);
            _records.Add(new AppendRecord(splitRec.LogicalOffset, splitRec.PhysicalOffset, prefixLen, newPhysLen));
            _logicalLength = length;
            _physicalLength = splitRec.PhysicalOffset + newPhysLen;
            _inner.SetLength(_physicalLength);
        }
        finally
        {
            MemorySecurity.ZeroMemory(prefixCopy.AsSpan(0, prefixLen));
            BufferLease.ByteArrayPool.Return(prefixCopy);
            BufferLease.ByteArrayPool.Return(newRecordBuf);
        }
    }

    public void Flush(bool flushToDisk)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_writable && _inner.Length != _physicalLength)
        {
            _inner.SetLength(_physicalLength);
        }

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
        this.InvalidateCache();

        _owner?.NotifyFileClosed();
        if (_ownsInnerFile)
        {
            _inner.Dispose();
        }
    }

    private void InitializeNewHeader(Bytes32 dek)
    {
        Csprng.Fill(_fileSalt);
        EncryptedFileHeader.DeriveFileKeys(dek, _fileSalt, out _headerKey, out _pageKey);
        this.InitializeNewHeaderStaticKey();
    }

    private void InitializeNewHeaderStaticKey()
    {
        Span<byte> file = stackalloc byte[AppendHeaderSize];
        Span<byte> header = file[..HeaderCopySize];
        Span<byte> plaintext = stackalloc byte[HeaderPlaintextSize];
        header.Clear();

        try
        {
            AppendMagic.CopyTo(header[..4]);
            header[4] = FormatVersion;
            header[5] = (byte)_cipherSuite;
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6, 2), 0);
            _fileSalt.AsSpan().CopyTo(header.Slice(8, EncryptedFileHeader.FileSaltSize));

            HeaderCanary.CopyTo(plaintext);
            BinaryPrimitives.WriteUInt64LittleEndian(plaintext[HeaderCanary.Length..], this.LastLsnWhenCopied);
            EnvelopeCipher.Encrypt(
                _headerKey.AsSpan(),
                plaintext,
                header[28..],
                header[..PrefixSize],
                1U,
                _cipherSuite,
                out int written);

            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), written);

            // The second copy keeps the whole segment readable when one of them is damaged.
            header.CopyTo(file[HeaderCopySize..]);
            _inner.WriteAt(0L, file);
            _inner.Flush(flushToDisk: true);
            _logicalLength = 0L;
            _physicalLength = AppendHeaderSize;
        }
        finally
        {
            MemorySecurity.ZeroMemory(plaintext);
            MemorySecurity.ZeroMemory(header);
        }
    }

    private int SealRecord(
        Span<byte> destination,
        long logicalOffset,
        ReadOnlySpan<byte> plaintext)
    {
        BuildRecordPrefix(destination[..RecordPrefixSize], logicalOffset, plaintext.Length);
        Span<byte> aad = stackalloc byte[RecordAadSize];
        this.BuildRecordAad(destination[..RecordPrefixSize], aad);
        _recordSeq++;
        EnvelopeCipher.Encrypt(
            _pageKey.AsSpan(),
            plaintext,
            destination[RecordPrefixSize..],
            aad,
            _recordSeq,
            _cipherSuite,
            out int written);
        return RecordPrefixSize + written;
    }
}
