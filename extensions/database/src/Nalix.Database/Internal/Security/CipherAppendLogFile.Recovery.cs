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
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Security;

internal sealed partial class CipherAppendLogFile
{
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
        if (!StorageFileIO.TryReadExactly(file, 0L, header) ||
            !EncryptionKeyGuards.ConstantTimeEquals(header[..4], AppendMagic))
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
                if (!StorageFileIO.TryReadExactly(_inner, physOffset + RecordPrefixSize, envelope))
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
        if (_rescue is not null)
        {
            // Rescue open: expose only the records before the damage and report it instead of failing.
            _rescue.RecordStorageDamage(
                _fileName,
                physOffset,
                $"Encrypted WAL record {_records.Count} at offset {physOffset} is corrupted.");
            return;
        }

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
                                if (StorageFileIO.TryReadExactly(_inner, candidateOffset + RecordPrefixSize, envSpan))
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
                                        // Records sealed in the same sync window share an older watermark, so keep
                                        // scanning: any later record may prove the damaged region was synced.
                                        foundLaterRecord = true;
                                        laterSyncedLogicalOffset = Math.Max(laterSyncedLogicalOffset, syncedOffset);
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

            return foundLaterRecord;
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
            if (!StorageFileIO.TryReadExactly(_inner, rec.PhysicalOffset + RecordPrefixSize, envelope))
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
}
