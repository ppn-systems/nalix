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

/// <summary>
/// Crash-safe, append-only AEAD log file (<c>"NLXA"</c>) used for <c>wal_*.seg</c> under <see cref="CipherStorageDevice"/>.
/// Writes an immutable 96-byte header once and seals each appended write as an independent AEAD record at EOF
/// carrying its synced logical watermark so torn tail writes, ENOSPC aborts, and unflushed buffered tail damage
/// never corrupt previously acknowledged commits while mid-segment corruption of flushed commits is rejected.
/// </summary>
internal sealed class CipherAppendLogFile : IStorageFile
{
    public const int AppendHeaderSize = 96;
    private const int PrefixSize = 24;
    private const int HeaderPlaintextSize = 8;
    private const int RecordPrefixSize = 36;
    private const int RecordAadSize = EncryptedFileHeader.FileSaltSize + RecordPrefixSize;
    private const byte FormatVersion = 2;

    private static ReadOnlySpan<byte> AppendMagic => "NLXA"u8;
    private static ReadOnlySpan<byte> RecordMagic => "NLXR"u8;
    private static ReadOnlySpan<byte> HeaderCanary => "NLXALOG2"u8;

    private readonly struct AppendRecord(long logicalOffset, long physicalOffset, int plainLength, int physicalLength)
    {
        public long LogicalOffset { get; } = logicalOffset;
        public long PhysicalOffset { get; } = physicalOffset;
        public int PlainLength { get; } = plainLength;
        public int PhysicalLength { get; } = physicalLength;
    }

    private readonly IStorageFile _inner;
    private readonly CipherStorageDevice? _owner;
    private readonly bool _writable;
    private readonly bool _ownsInnerFile;
    private CipherSuiteType _cipherSuite;
    private readonly int _envelopeOverhead;
    private readonly byte[] _fileSalt;
    private readonly List<AppendRecord> _records = [];
    private Bytes32 _headerKey;
    private Bytes32 _pageKey;
    private long _logicalLength;
    private long _physicalLength;
    private long _lastSyncedLogicalLength;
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
                _envelopeOverhead = EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
                this.InitializeNewHeader(dek);
            }
            else if (writable && (inner.Length < AppendHeaderSize || IsAllZeroBytes(inner)))
            {
                // Torn header or zero-filled new last WAL segment: reset to empty so WAL recovery deletes it cleanly.
                _cipherSuite = defaultSuite;
                _envelopeOverhead = EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
                _inner.SetLength(0L);
                _inner.Flush(flushToDisk: true);
                _logicalLength = 0L;
                _physicalLength = 0L;
                _lastSyncedLogicalLength = 0L;
            }
            else
            {
                this.ReadHeader(dek);
                _envelopeOverhead = EncryptionKeyGuards.GetEnvelopeOverhead(_cipherSuite);
                this.ScanRecords();
                _lastSyncedLogicalLength = _logicalLength;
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

    public static bool IsAllZeroBytes(IStorageFile file)
    {
        long total = file.Length;
        if (total == 0L)
        {
            return true;
        }

        byte[] buf = BufferLease.ByteArrayPool.Rent(4096);
        try
        {
            long offset = 0L;
            while (offset < total)
            {
                int toRead = (int)Math.Min(4096L, total - offset);
                int read = file.ReadAt(offset, buf.AsSpan(0, toRead));
                if (read == 0)
                {
                    break;
                }

                if (buf.AsSpan(0, read).IndexOfAnyExcept((byte)0) >= 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(buf);
        }
    }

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

            ReadHeaderStatic(file, dek, fileSalt, out _, out headerKey, out pageKey);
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
            Span<byte> plainRecord = this.GetOrDecryptRecord(recordIndex, rec);

            int offsetInRecord = (int)(offset + copied - rec.LogicalOffset);
            int take = Math.Min(rec.PlainLength - offsetInRecord, totalToRead - copied);
            plainRecord.Slice(offsetInRecord, take).CopyTo(destination.Slice(copied, take));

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
            BuildRecordPrefix(
                dst[..RecordPrefixSize],
                _records.Count,
                offset,
                source.Length,
                _lastSyncedLogicalLength);

            Span<byte> aad = stackalloc byte[RecordAadSize];
            this.BuildRecordAad(dst[..RecordPrefixSize], aad);

            _recordSeq++;
            EnvelopeCipher.Encrypt(
                _pageKey.AsSpan(),
                source,
                dst[RecordPrefixSize..],
                aad,
                _recordSeq,
                _cipherSuite,
                out int written);

            int actualPhysLen = RecordPrefixSize + written;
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
            _records.Clear();
            _logicalLength = 0L;
            _physicalLength = AppendHeaderSize;
            _lastSyncedLogicalLength = 0L;
            _inner.SetLength(AppendHeaderSize);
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
            if (_lastSyncedLogicalLength > _logicalLength)
            {
                _lastSyncedLogicalLength = _logicalLength;
            }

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

            long newSyncedWatermark = Math.Min(_lastSyncedLogicalLength, splitRec.LogicalOffset);
            Span<byte> dst = newRecordBuf.AsSpan(0, RecordPrefixSize + prefixLen + _envelopeOverhead);
            BuildRecordPrefix(dst[..RecordPrefixSize], keepCount, splitRec.LogicalOffset, prefixLen, newSyncedWatermark);

            Span<byte> aad = stackalloc byte[RecordAadSize];
            this.BuildRecordAad(dst[..RecordPrefixSize], aad);

            _recordSeq++;
            EnvelopeCipher.Encrypt(
                _pageKey.AsSpan(),
                prefixCopy.AsSpan(0, prefixLen),
                dst[RecordPrefixSize..],
                aad,
                _recordSeq,
                _cipherSuite,
                out int written);

            int newPhysLen = RecordPrefixSize + written;
            _inner.WriteAt(splitRec.PhysicalOffset, dst[..newPhysLen]);

            _records.RemoveRange(keepCount, _records.Count - keepCount);
            _records.Add(new AppendRecord(splitRec.LogicalOffset, splitRec.PhysicalOffset, prefixLen, newPhysLen));
            _logicalLength = length;
            _physicalLength = splitRec.PhysicalOffset + newPhysLen;
            if (_lastSyncedLogicalLength > _logicalLength)
            {
                _lastSyncedLogicalLength = _logicalLength;
            }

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
        if (flushToDisk && _logicalLength > _lastSyncedLogicalLength)
        {
            _lastSyncedLogicalLength = _logicalLength;
        }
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
        Span<byte> header = stackalloc byte[AppendHeaderSize];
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
            EnvelopeCipher.Encrypt(
                _headerKey.AsSpan(),
                plaintext,
                header[28..],
                header[..PrefixSize],
                1U,
                _cipherSuite,
                out int written);

            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), written);
            _inner.WriteAt(0L, header);
            _inner.Flush(flushToDisk: true);
            _logicalLength = 0L;
            _physicalLength = AppendHeaderSize;
            _lastSyncedLogicalLength = 0L;
            _recordSeq = 0U;
        }
        finally
        {
            MemorySecurity.ZeroMemory(plaintext);
            MemorySecurity.ZeroMemory(header);
        }
    }

    private void ReadHeader(Bytes32 dek)
        => ReadHeaderStatic(_inner, dek, _fileSalt, out _cipherSuite, out _headerKey, out _pageKey);

    private static void ReadHeaderStatic(
        IStorageFile file,
        Bytes32 dek,
        Span<byte> fileSaltOut,
        out CipherSuiteType suite,
        out Bytes32 headerKey,
        out Bytes32 pageKey)
    {
        headerKey = default;
        pageKey = default;

        if (file.Length < AppendHeaderSize)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                $"Encrypted WAL header is truncated ({file.Length} bytes).");
        }

        Span<byte> header = stackalloc byte[AppendHeaderSize];
        int totalRead = 0;
        while (totalRead < AppendHeaderSize)
        {
            int read = file.ReadAt(totalRead, header[totalRead..]);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        if (totalRead != AppendHeaderSize || !EncryptionKeyGuards.ConstantTimeEquals(header[..4], AppendMagic))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                "Encrypted WAL file is missing the expected magic header.");
        }

        byte version = header[4];
        if (version != FormatVersion)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.UnsupportedFormatVersion,
                $"Encrypted WAL file declares unsupported format version {version}.");
        }

        suite = (CipherSuiteType)header[5];
        if (!EncryptionKeyGuards.IsSupportedAeadSuite(suite))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                $"Encrypted WAL file declares unsupported cipher suite '{suite}'.");
        }

        int envelopeLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(24, 4));
        int expectedEnvelopeLen = HeaderPlaintextSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite);
        if (envelopeLen != expectedEnvelopeLen || 28 + envelopeLen > AppendHeaderSize)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                $"Encrypted WAL header envelope length ({envelopeLen}) is invalid.");
        }

        header.Slice(8, EncryptedFileHeader.FileSaltSize).CopyTo(fileSaltOut);
        EncryptedFileHeader.DeriveFileKeys(dek, fileSaltOut, out headerKey, out pageKey);

        Span<byte> plaintext = stackalloc byte[HeaderPlaintextSize];
        try
        {
            if (!EnvelopeCipher.TryDecrypt(
                headerKey.AsSpan(),
                header.Slice(28, envelopeLen),
                plaintext,
                header[..PrefixSize],
                suite,
                out int written,
                out _) ||
                written != HeaderPlaintextSize ||
                !EncryptionKeyGuards.ConstantTimeEquals(plaintext, HeaderCanary))
            {
                Bytes32.Wipe(ref headerKey);
                Bytes32.Wipe(ref pageKey);
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    "Encrypted WAL header failed AEAD authentication.");
            }
        }
        finally
        {
            MemorySecurity.ZeroMemory(plaintext);
        }
    }

    private void ScanRecords()
    {
        long physFileLen = _inner.Length;
        long physOffset = AppendHeaderSize;
        long logicalOffset = 0L;
        Span<byte> prefix = stackalloc byte[RecordPrefixSize];
        Span<byte> aad = stackalloc byte[RecordAadSize];

        while (physOffset < physFileLen)
        {
            long remaining = physFileLen - physOffset;
            if (remaining < RecordPrefixSize)
            {
                this.HandleDamagedRecord(physOffset, logicalOffset, physFileLen);
                break;
            }

            if (_inner.ReadAt(physOffset, prefix) != RecordPrefixSize)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    $"Encrypted WAL failed reading record prefix at offset {physOffset}.");
            }

            if (!TryParseRecordPrefix(
                prefix,
                _records.Count,
                logicalOffset,
                out int plainLen,
                out _))
            {
                this.HandleDamagedRecord(physOffset, logicalOffset, physFileLen);
                break;
            }

            int totalPhysLen = RecordPrefixSize + plainLen + _envelopeOverhead;
            if (plainLen > int.MaxValue - RecordPrefixSize - _envelopeOverhead ||
                physOffset + totalPhysLen > physFileLen)
            {
                this.HandleDamagedRecord(physOffset, logicalOffset, physFileLen);
                break;
            }

            int envelopeLen = plainLen + _envelopeOverhead;
            byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(envelopeLen);
            byte[] plainBuf = BufferLease.ByteArrayPool.Rent(plainLen);
            try
            {
                Span<byte> envelope = cipherBuf.AsSpan(0, envelopeLen);
                if (!ReadExact(_inner, physOffset + RecordPrefixSize, envelope))
                {
                    throw new DatabaseEncryptionException(
                        DatabaseEncryptionErrorCode.AuthenticationFailed,
                        $"Encrypted WAL record at offset {physOffset} could not be read.");
                }

                this.BuildRecordAad(prefix, aad);

                if (!EnvelopeCipher.TryDecrypt(
                    _pageKey.AsSpan(),
                    envelope,
                    plainBuf.AsSpan(0, plainLen),
                    aad,
                    _cipherSuite,
                    out int written,
                    out uint seq) || written != plainLen)
                {
                    this.HandleDamagedRecord(physOffset, logicalOffset, physFileLen);
                    break;
                }

                if (seq > _recordSeq)
                {
                    _recordSeq = seq;
                }

                _records.Add(new AppendRecord(logicalOffset, physOffset, plainLen, totalPhysLen));
                logicalOffset = checked(logicalOffset + plainLen);
                physOffset = checked(physOffset + totalPhysLen);
            }
            finally
            {
                MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, plainLen));
                BufferLease.ByteArrayPool.Return(plainBuf);
                BufferLease.ByteArrayPool.Return(cipherBuf);
            }
        }

        _logicalLength = logicalOffset;
        _physicalLength = physOffset;
    }

    private void HandleDamagedRecord(long physOffset, long lastGoodLogicalOffset, long physFileLen)
    {
        if (!_writable)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.AuthenticationFailed,
                $"Encrypted WAL record {_records.Count} at offset {physOffset} is corrupted.");
        }

        if (this.ScanForwardForAuthenticatedRecord(
                physOffset + 1L,
                physFileLen,
                out bool foundLaterRecord,
                out long laterSyncedLogicalOffset) &&
            foundLaterRecord &&
            laterSyncedLogicalOffset > lastGoodLogicalOffset)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.AuthenticationFailed,
                $"Encrypted WAL record {_records.Count} at offset {physOffset} is corrupted before later synced commits.");
        }

        _inner.SetLength(physOffset);
        _inner.Flush(flushToDisk: true);
    }

    private bool ScanForwardForAuthenticatedRecord(
        long startOffset,
        long physFileLen,
        out bool foundLaterRecord,
        out long laterSyncedLogicalOffset)
    {
        foundLaterRecord = false;
        laterSyncedLogicalOffset = 0L;

        if (physFileLen - startOffset < RecordPrefixSize)
        {
            return false;
        }

        const int windowSize = 4096;
        byte[] scanBuf = BufferLease.ByteArrayPool.Rent(windowSize + 3);
        Span<byte> prefix = stackalloc byte[RecordPrefixSize];
        Span<byte> aad = stackalloc byte[RecordAadSize];
        long cursor = startOffset;

        try
        {
            while (cursor <= physFileLen - RecordPrefixSize)
            {
                int chunkLen = (int)Math.Min(windowSize, physFileLen - cursor);
                int read = _inner.ReadAt(cursor, scanBuf.AsSpan(0, chunkLen));
                if (read < 4)
                {
                    break;
                }

                int searchPos = 0;
                while (searchPos <= read - 4)
                {
                    int idx = scanBuf.AsSpan(searchPos, read - searchPos).IndexOf(RecordMagic);
                    if (idx < 0)
                    {
                        break;
                    }

                    long candidateOffset = cursor + searchPos + idx;
                    if (candidateOffset + RecordPrefixSize <= physFileLen &&
                        _inner.ReadAt(candidateOffset, prefix) == RecordPrefixSize)
                    {
                        int plainLen = BinaryPrimitives.ReadInt32LittleEndian(prefix.Slice(4, 4));
                        uint invPlainLen = BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4));
                        long recIdx = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(12, 8));
                        long recLogOffset = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(20, 8));
                        long syncedOffset = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(28, 8));

                        if (plainLen > 0 &&
                            unchecked((uint)plainLen) == ~invPlainLen &&
                            recIdx > _records.Count &&
                            recLogOffset > 0L &&
                            syncedOffset >= 0L &&
                            plainLen <= int.MaxValue - RecordPrefixSize - _envelopeOverhead &&
                            candidateOffset + RecordPrefixSize + plainLen + _envelopeOverhead <= physFileLen)
                        {
                            int envLen = plainLen + _envelopeOverhead;
                            byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(envLen);
                            byte[] plainBuf = BufferLease.ByteArrayPool.Rent(plainLen);
                            try
                            {
                                Span<byte> envSpan = cipherBuf.AsSpan(0, envLen);
                                if (ReadExact(_inner, candidateOffset + RecordPrefixSize, envSpan))
                                {
                                    this.BuildRecordAad(prefix, aad);
                                    if (EnvelopeCipher.TryDecrypt(
                                        _pageKey.AsSpan(),
                                        envSpan,
                                        plainBuf.AsSpan(0, plainLen),
                                        aad,
                                        _cipherSuite,
                                        out int written,
                                        out _) && written == plainLen)
                                    {
                                        foundLaterRecord = true;
                                        laterSyncedLogicalOffset = syncedOffset;
                                        return true;
                                    }
                                }
                            }
                            finally
                            {
                                MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, plainLen));
                                BufferLease.ByteArrayPool.Return(plainBuf);
                                BufferLease.ByteArrayPool.Return(cipherBuf);
                            }
                        }
                    }

                    searchPos += idx + 1;
                }

                cursor += Math.Max(1, read - 3);
            }

            return false;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(scanBuf);
        }
    }

    private Span<byte> GetOrDecryptRecord(int recordIndex, AppendRecord rec)
    {
        if (_cachedRecordIndex == recordIndex && _cachedPlainBuf is not null)
        {
            return _cachedPlainBuf.AsSpan(0, rec.PlainLength);
        }

        int envelopeLen = rec.PhysicalLength - RecordPrefixSize;
        byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(envelopeLen);
        byte[] plainBuf = BufferLease.ByteArrayPool.Rent(rec.PlainLength);
        Span<byte> prefix = stackalloc byte[RecordPrefixSize];
        try
        {
            if (_inner.ReadAt(rec.PhysicalOffset, prefix) != RecordPrefixSize)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    $"Encrypted WAL record {recordIndex} prefix could not be read.");
            }

            Span<byte> envelope = cipherBuf.AsSpan(0, envelopeLen);
            if (!ReadExact(_inner, rec.PhysicalOffset + RecordPrefixSize, envelope))
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    $"Encrypted WAL record {recordIndex} is truncated.");
            }

            Span<byte> aad = stackalloc byte[RecordAadSize];
            this.BuildRecordAad(prefix, aad);

            if (!EnvelopeCipher.TryDecrypt(
                _pageKey.AsSpan(),
                envelope,
                plainBuf.AsSpan(0, rec.PlainLength),
                aad,
                _cipherSuite,
                out int written,
                out _) || written != rec.PlainLength)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    $"Encrypted WAL record {recordIndex} failed AEAD authentication.");
            }

            this.InvalidateCache();
            _cachedPlainBuf = plainBuf;
            _cachedRecordIndex = recordIndex;
            plainBuf = [];
            return _cachedPlainBuf.AsSpan(0, rec.PlainLength);
        }
        finally
        {
            if (plainBuf.Length > 0)
            {
                MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, rec.PlainLength));
                BufferLease.ByteArrayPool.Return(plainBuf);
            }

            BufferLease.ByteArrayPool.Return(cipherBuf);
        }
    }

    private int FindRecordIndex(long logicalOffset)
    {
        int lo = 0;
        int hi = _records.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            AppendRecord rec = _records[mid];
            if (logicalOffset < rec.LogicalOffset)
            {
                hi = mid - 1;
            }
            else if (logicalOffset >= rec.LogicalOffset + rec.PlainLength)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return _records.Count;
    }

    private static void BuildRecordPrefix(
        Span<byte> prefix,
        long recordIndex,
        long logicalOffset,
        int plainLength,
        long syncedLogicalOffset)
    {
        RecordMagic.CopyTo(prefix[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.Slice(4, 4), plainLength);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(8, 4), ~unchecked((uint)plainLength));
        BinaryPrimitives.WriteInt64LittleEndian(prefix.Slice(12, 8), recordIndex);
        BinaryPrimitives.WriteInt64LittleEndian(prefix.Slice(20, 8), logicalOffset);
        BinaryPrimitives.WriteInt64LittleEndian(prefix.Slice(28, 8), syncedLogicalOffset);
    }

    private static bool TryParseRecordPrefix(
        ReadOnlySpan<byte> prefix,
        long expectedRecordIndex,
        long expectedLogicalOffset,
        out int plainLength,
        out long syncedLogicalOffset)
    {
        plainLength = 0;
        syncedLogicalOffset = 0L;

        if (!EncryptionKeyGuards.ConstantTimeEquals(prefix[..4], RecordMagic))
        {
            return false;
        }

        plainLength = BinaryPrimitives.ReadInt32LittleEndian(prefix.Slice(4, 4));
        uint invPlainLen = BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4));
        long recIdx = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(12, 8));
        long recLogOffset = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(20, 8));
        syncedLogicalOffset = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(28, 8));

        return plainLength > 0 &&
               unchecked((uint)plainLength) == ~invPlainLen &&
               recIdx == expectedRecordIndex &&
               recLogOffset == expectedLogicalOffset &&
               syncedLogicalOffset >= 0L;
    }

    private void BuildRecordAad(ReadOnlySpan<byte> recordPrefix, Span<byte> aad)
    {
        _fileSalt.AsSpan().CopyTo(aad[..EncryptedFileHeader.FileSaltSize]);
        recordPrefix[..RecordPrefixSize].CopyTo(aad[EncryptedFileHeader.FileSaltSize..]);
    }

    private void InvalidateCache()
    {
        if (_cachedPlainBuf is not null)
        {
            MemorySecurity.ZeroMemory(_cachedPlainBuf);
            BufferLease.ByteArrayPool.Return(_cachedPlainBuf);
            _cachedPlainBuf = null;
        }

        _cachedRecordIndex = -1;
    }

    private static bool ReadExact(IStorageFile file, long offset, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = file.ReadAt(offset + totalRead, destination[totalRead..]);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }
}
