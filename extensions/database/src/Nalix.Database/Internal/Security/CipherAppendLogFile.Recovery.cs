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
    private static void ReadHeader(
        IStorageFile file,
        Bytes32 dek,
        Span<byte> fileSaltOut,
        out CipherSuiteType suite,
        out Bytes32 headerKey,
        out Bytes32 pageKey,
        out ulong lastLsnWhenCopied)
    {
        try
        {
            ReadHeaderCopy(file, HeaderCopySize, dek, fileSaltOut, out suite, out headerKey, out pageKey, out lastLsnWhenCopied);
        }
        catch (DatabaseEncryptionException)
        {
            ReadHeaderCopy(file, 0L, dek, fileSaltOut, out suite, out headerKey, out pageKey, out lastLsnWhenCopied);
        }
    }

    private static void ReadHeaderCopy(
        IStorageFile file,
        long offset,
        Bytes32 dek,
        Span<byte> fileSaltOut,
        out CipherSuiteType suite,
        out Bytes32 headerKey,
        out Bytes32 pageKey,
        out ulong lastLsnWhenCopied)
    {
        headerKey = default;
        pageKey = default;

        Span<byte> header = stackalloc byte[HeaderCopySize];
        if (!StorageFileIO.TryReadExactly(file, offset, header) ||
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
        if (envelopeLen != expectedEnvelopeLen || 28 + envelopeLen > HeaderCopySize)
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
                !EncryptionKeyGuards.ConstantTimeEquals(plaintext[..HeaderCanary.Length], HeaderCanary))
            {
                Bytes32.Wipe(ref headerKey);
                Bytes32.Wipe(ref pageKey);
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    "Encrypted WAL header failed AEAD authentication.");
            }

            lastLsnWhenCopied = BinaryPrimitives.ReadUInt64LittleEndian(plaintext[HeaderCanary.Length..]);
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

        while (physOffset < physFileLen)
        {
            long recordOffset = physOffset;
            long recordLogicalOffset;
            int plainLen;
            while (!this.TryAuthenticateRecord(recordOffset, physFileLen, logicalOffset, out recordLogicalOffset, out plainLen))
            {
                recordOffset = StorageFileIO.IndexOf(_inner, recordOffset + 1L, physFileLen, RecordMagic);
                if (recordOffset < 0L)
                {
                    // No record follows. Expose the rest as well, so the log sees that its end is not clean.
                    _logicalLength = logicalOffset;
                    this.AddTrailingHole(physOffset, physFileLen);
                    return;
                }
            }

            if (recordLogicalOffset > logicalOffset)
            {
                _records.Add(new AppendRecord(
                    logicalOffset,
                    physOffset,
                    recordLogicalOffset - logicalOffset,
                    recordOffset - physOffset,
                    isHole: true));
            }

            int physLen = RecordPrefixSize + plainLen + _envelopeOverhead;
            _records.Add(new AppendRecord(recordLogicalOffset, recordOffset, plainLen, physLen));
            logicalOffset = checked(recordLogicalOffset + plainLen);
            physOffset = recordOffset + physLen;
        }

        _logicalLength = logicalOffset;
        _physicalLength = physOffset;
    }

    private void AddTrailingHole(long physOffset, long physFileLen)
    {
        long length = physFileLen - physOffset;
        _records.Add(new AppendRecord(_logicalLength, physOffset, length, length, isHole: true));
        _logicalLength = checked(_logicalLength + length);
        _physicalLength = physFileLen;
    }

    /// <summary>
    /// Verifies the record at <paramref name="physOffset"/>, which must not start before <paramref name="minLogicalOffset"/>.
    /// </summary>
    private bool TryAuthenticateRecord(
        long physOffset,
        long physFileLen,
        long minLogicalOffset,
        out long logicalOffset,
        out int plainLength)
    {
        logicalOffset = 0L;
        plainLength = 0;
        Span<byte> prefix = stackalloc byte[RecordPrefixSize];
        if (physFileLen - physOffset < RecordPrefixSize ||
            !StorageFileIO.TryReadExactly(_inner, physOffset, prefix) ||
            !prefix[..4].SequenceEqual(RecordMagic))
        {
            return false;
        }

        plainLength = BinaryPrimitives.ReadInt32LittleEndian(prefix.Slice(4, 4));
        logicalOffset = BinaryPrimitives.ReadInt64LittleEndian(prefix.Slice(12, 8));
        if (plainLength <= 0 ||
            unchecked((uint)plainLength) != ~BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4)) ||
            logicalOffset < minLogicalOffset ||
            plainLength > int.MaxValue - RecordPrefixSize - _envelopeOverhead ||
            plainLength > physFileLen - physOffset - RecordPrefixSize - _envelopeOverhead)
        {
            return false;
        }

        int envelopeLen = plainLength + _envelopeOverhead;
        byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(envelopeLen);
        byte[] plainBuf = BufferLease.ByteArrayPool.Rent(plainLength);
        try
        {
            Span<byte> envelope = cipherBuf.AsSpan(0, envelopeLen);
            if (!StorageFileIO.TryReadExactly(_inner, physOffset + RecordPrefixSize, envelope))
            {
                return false;
            }

            Span<byte> aad = stackalloc byte[RecordAadSize];
            this.BuildRecordAad(prefix, aad);
            if (!EnvelopeCipher.TryDecrypt(
                _pageKey.AsSpan(),
                envelope,
                plainBuf.AsSpan(0, plainLength),
                aad,
                _cipherSuite,
                out int written,
                out uint seq) || written != plainLength)
            {
                return false;
            }

            _recordSeq = Math.Max(_recordSeq, seq);
            return true;
        }
        finally
        {
            MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, plainLength));
            BufferLease.ByteArrayPool.Return(plainBuf);
            BufferLease.ByteArrayPool.Return(cipherBuf);
        }
    }

    private Span<byte> GetOrDecryptRecord(int recordIndex, AppendRecord rec)
    {
        if (_cachedRecordIndex == recordIndex && _cachedPlainBuf is not null)
        {
            return _cachedPlainBuf.AsSpan(0, (int)rec.PlainLength);
        }

        if (rec.IsHole)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.AuthenticationFailed,
                $"Encrypted WAL is damaged at offset {rec.PhysicalOffset}.");
        }

        int plainLength = (int)rec.PlainLength;
        int envelopeLen = plainLength + _envelopeOverhead;
        byte[] cipherBuf = BufferLease.ByteArrayPool.Rent(envelopeLen);
        byte[] plainBuf = BufferLease.ByteArrayPool.Rent(plainLength);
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
                plainBuf.AsSpan(0, plainLength),
                aad,
                _cipherSuite,
                out int written,
                out _) || written != plainLength)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    $"Encrypted WAL record {recordIndex} failed AEAD authentication.");
            }

            this.InvalidateCache();
            _cachedPlainBuf = plainBuf;
            _cachedRecordIndex = recordIndex;
            plainBuf = [];
            return _cachedPlainBuf.AsSpan(0, plainLength);
        }
        finally
        {
            if (plainBuf.Length > 0)
            {
                MemorySecurity.ZeroMemory(plainBuf.AsSpan(0, plainLength));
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

    private static void BuildRecordPrefix(Span<byte> prefix, long logicalOffset, int plainLength)
    {
        RecordMagic.CopyTo(prefix[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.Slice(4, 4), plainLength);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(8, 4), ~unchecked((uint)plainLength));
        BinaryPrimitives.WriteInt64LittleEndian(prefix.Slice(12, 8), logicalOffset);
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
