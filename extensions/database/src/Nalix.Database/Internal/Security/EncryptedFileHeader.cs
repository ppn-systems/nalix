// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Numerics;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Options;

namespace Nalix.Database.Internal.Security;

internal static class EncryptedFileHeader
{
    public const int FileHeaderSize = 128;
    public const int FileSaltSize = 16;
    public const int PrefixSize = 28;
    private const int HeaderPlaintextSize = 16;
    private const byte FormatVersion = 1;

    private static ReadOnlySpan<byte> FileMagic => "NLXE"u8;
    private static ReadOnlySpan<byte> HeaderKeyInfo => "nalix-db/file/v1/header"u8;
    private static ReadOnlySpan<byte> PageKeyInfo => "nalix-db/file/v1/page"u8;

    public static void DeriveFileKeys(
        Bytes32 dek,
        ReadOnlySpan<byte> fileSalt,
        out Bytes32 headerKey,
        out Bytes32 pageKey)
    {
        Bytes32 prk = HkdfKeccak256.Extract(fileSalt, dek.AsSpan());
        try
        {
            headerKey = HkdfKeccak256.Expand(prk, HeaderKeyInfo);
            pageKey = HkdfKeccak256.Expand(prk, PageKeyInfo);
        }
        finally
        {
            Bytes32.Wipe(ref prk);
        }
    }

    public static bool HasEncryptedMagic(IStorageDevice inner, string relativePath)
    {
        try
        {
            using IStorageFile file = inner.OpenFile(relativePath, writable: false);
            if (file.Length < 4)
            {
                return false;
            }

            Span<byte> magic = stackalloc byte[4];
            int read = file.ReadAt(0L, magic);
            return read == 4 &&
                   (EncryptionKeyGuards.ConstantTimeEquals(magic, FileMagic) ||
                    CipherAppendLogFile.HasAppendMagic(magic));
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static bool TryValidateHeaderWithDek(IStorageDevice inner, string relativePath, Bytes32 dek)
    {
        Bytes32 headerKey = default;
        Bytes32 pageKey = default;
        Span<byte> fileSalt = stackalloc byte[FileSaltSize];
        if (DatabaseVaultFile.IsWalSegmentFileName(relativePath))
        {
            return CipherAppendLogFile.TryValidateWithDek(inner, relativePath, dek);
        }

        try
        {
            using IStorageFile file = inner.OpenFile(relativePath, writable: false);
            ReadHeader(
                file,
                dek,
                out CipherSuiteType suite,
                out int pageSize,
                fileSalt,
                out headerKey,
                out pageKey,
                out long logicalLength,
                out _);

            return file.Length >= GetEndOfPages(suite, pageSize, logicalLength);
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

    public static void WriteHeader(
        IStorageFile inner,
        CipherSuiteType suite,
        int pageSize,
        ReadOnlySpan<byte> fileSalt,
        Bytes32 headerKey,
        long logicalLength,
        uint headerSeq)
    {
        Span<byte> header = stackalloc byte[FileHeaderSize];
        Span<byte> plaintext = stackalloc byte[HeaderPlaintextSize];
        header.Clear();

        try
        {
            FileMagic.CopyTo(header[..4]);
            header[4] = FormatVersion;
            header[5] = (byte)suite;
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6, 2), 0);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), pageSize);
            fileSalt.CopyTo(header.Slice(12, FileSaltSize));

            BinaryPrimitives.WriteInt64LittleEndian(plaintext[..8], logicalLength);
            BinaryPrimitives.WriteUInt64LittleEndian(plaintext.Slice(8, 8), 0UL);

            EnvelopeCipher.Encrypt(
                headerKey.AsSpan(),
                plaintext,
                header[32..],
                header[..PrefixSize],
                headerSeq,
                suite,
                out int written);

            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), written);
            inner.WriteAt(0L, header);
        }
        finally
        {
            MemorySecurity.ZeroMemory(plaintext);
            MemorySecurity.ZeroMemory(header);
        }
    }

    /// <summary>
    /// Copies the header of a complete file behind its last page, so that damage to the first bytes does not make the whole file
    /// unreadable. The next page that is written there replaces the copy.
    /// </summary>
    public static void WriteCopy(IStorageFile inner, long endOfPages)
    {
        Span<byte> header = stackalloc byte[FileHeaderSize];
        if (StorageFileIO.TryReadExactly(inner, 0L, header))
        {
            inner.WriteAt(endOfPages, header);
        }
    }

    /// <summary>
    /// Reads and authenticates the header of a file. When it is damaged, the copy behind the last page is used if it is authentic and
    /// belongs to a file of exactly this length.
    /// </summary>
    public static void ReadHeader(
        IStorageFile inner,
        Bytes32 dek,
        out CipherSuiteType suite,
        out int pageSize,
        Span<byte> fileSaltOut,
        out Bytes32 headerKey,
        out Bytes32 pageKey,
        out long logicalLength,
        out uint headerSeq)
    {
        try
        {
            ReadHeaderAt(inner, 0L, dek, out suite, out pageSize, fileSaltOut, out headerKey, out pageKey, out logicalLength, out headerSeq);
        }
        catch (DatabaseEncryptionException) when (inner.Length >= 2 * FileHeaderSize)
        {
            long copyOffset = inner.Length - FileHeaderSize;
            try
            {
                ReadHeaderAt(
                    inner, copyOffset, dek, out suite, out pageSize, fileSaltOut, out headerKey, out pageKey, out logicalLength, out headerSeq);
            }
            catch (DatabaseEncryptionException)
            {
                suite = default;
                pageSize = 0;
                logicalLength = -1L;
                headerSeq = 0U;
                headerKey = default;
                pageKey = default;
            }

            if (logicalLength < 0L || copyOffset != GetEndOfPages(suite, pageSize, logicalLength))
            {
                Bytes32.Wipe(ref headerKey);
                Bytes32.Wipe(ref pageKey);
                throw;
            }
        }
    }

    public static long GetEndOfPages(CipherSuiteType suite, int pageSize, long logicalLength)
    {
        long pages = logicalLength <= 0L ? 0L : (logicalLength + pageSize - 1L) / pageSize;
        return checked(FileHeaderSize + (pages * (pageSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite))));
    }

    private static void ReadHeaderAt(
        IStorageFile inner,
        long offset,
        Bytes32 dek,
        out CipherSuiteType suite,
        out int pageSize,
        Span<byte> fileSaltOut,
        out Bytes32 headerKey,
        out Bytes32 pageKey,
        out long logicalLength,
        out uint headerSeq)
    {
        headerKey = default;
        pageKey = default;

        if (inner.Length < FileHeaderSize)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                $"Encrypted file header is truncated ({inner.Length} bytes).");
        }

        Span<byte> header = stackalloc byte[FileHeaderSize];
        if (!StorageFileIO.TryReadExactly(inner, offset, header))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                "Encrypted file header could not be read completely.");
        }

        if (!EncryptionKeyGuards.ConstantTimeEquals(header[..4], FileMagic))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                "Encrypted file is missing the expected magic header.");
        }

        byte version = header[4];
        if (version != FormatVersion)
        {
            // The version is authenticated: a header that is valid with the supported version has a damaged version field.
            header[4] = FormatVersion;
            throw IsAuthentic(header, dek)
                ? new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.CorruptedFileHeader,
                    $"Encrypted file header has a damaged format version field ({version}).")
                : new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.UnsupportedFormatVersion,
                    $"Encrypted file declares unsupported format version {version}.");
        }

        suite = (CipherSuiteType)header[5];
        if (!EncryptionKeyGuards.IsSupportedAeadSuite(suite))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                $"Encrypted file declares unsupported cipher suite '{suite}'.");
        }

        pageSize = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));
        if (pageSize < DatabaseEncryptionOptions.MinPageSize ||
            pageSize > DatabaseEncryptionOptions.MaxPageSize ||
            !BitOperations.IsPow2(pageSize))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                $"Encrypted file declares invalid page size {pageSize}.");
        }

        int envelopeLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(28, 4));
        int expectedEnvelopeLen = HeaderPlaintextSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite);
        if (envelopeLen != expectedEnvelopeLen || 32 + envelopeLen > FileHeaderSize)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedFileHeader,
                $"Encrypted file header envelope length ({envelopeLen}) is invalid.");
        }

        header.Slice(12, FileSaltSize).CopyTo(fileSaltOut);
        DeriveFileKeys(dek, fileSaltOut, out headerKey, out pageKey);

        Span<byte> plaintext = stackalloc byte[HeaderPlaintextSize];
        try
        {
            if (!EnvelopeCipher.TryDecrypt(
                headerKey.AsSpan(),
                header.Slice(32, envelopeLen),
                plaintext,
                header[..PrefixSize],
                suite,
                out int written,
                out headerSeq) || written != HeaderPlaintextSize)
            {
                Bytes32.Wipe(ref headerKey);
                Bytes32.Wipe(ref pageKey);
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.AuthenticationFailed,
                    "Encrypted file header failed AEAD authentication.");
            }

            logicalLength = BinaryPrimitives.ReadInt64LittleEndian(plaintext[..8]);
            if (logicalLength < 0L)
            {
                Bytes32.Wipe(ref headerKey);
                Bytes32.Wipe(ref pageKey);
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.CorruptedFileHeader,
                    $"Encrypted file header declares negative logical length ({logicalLength}).");
            }
        }
        finally
        {
            MemorySecurity.ZeroMemory(plaintext);
        }
    }

    private static bool IsAuthentic(ReadOnlySpan<byte> header, Bytes32 dek)
    {
        CipherSuiteType suite = (CipherSuiteType)header[5];
        if (!EncryptionKeyGuards.IsSupportedAeadSuite(suite))
        {
            return false;
        }

        DeriveFileKeys(dek, header.Slice(12, FileSaltSize), out Bytes32 headerKey, out Bytes32 pageKey);
        Span<byte> plaintext = stackalloc byte[HeaderPlaintextSize];
        try
        {
            return EnvelopeCipher.TryDecrypt(
                headerKey.AsSpan(),
                header.Slice(32, HeaderPlaintextSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite)),
                plaintext,
                header[..PrefixSize],
                suite,
                out _,
                out _);
        }
        finally
        {
            Bytes32.Wipe(ref headerKey);
            Bytes32.Wipe(ref pageKey);
            MemorySecurity.ZeroMemory(plaintext);
        }
    }
}
