// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Security;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Security;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Options;
using Nalix.Environment.Memory;
using Nalix.Environment.Random;

namespace Nalix.Database.Storage;

/// <summary>
/// Transparently encrypts and authenticates all database files stored on an inner <see cref="IStorageDevice"/>
/// using page-level AEAD (<see cref="Codec.Security.EnvelopeCipher"/>) and an HKDF-Keccak256 envelope key hierarchy (<c>db.vault</c>).
/// </summary>
public sealed class CipherStorageDevice : IStorageDevice
{
    private const int MigrationCopyChunkSize = 65536;

    private readonly Lock _gate = new();
    private readonly IStorageDevice _inner;
    private readonly bool _ownsInnerDevice;
    private readonly CipherSuiteType _cipherSuite;
    private readonly int _pageSize;
    private Bytes32 _dek;
    private ulong _keyGeneration;
    private readonly RescueRecorder? _rescue;
    private int _openFileCount;
    private int _disposed;

    /// <summary>
    /// Gets the AEAD cipher suite active on this encrypted storage device.
    /// </summary>
    public CipherSuiteType CipherSuite => _cipherSuite;

    /// <summary>
    /// Gets the logical plaintext page size in bytes active on this encrypted storage device.
    /// </summary>
    public int PageSize => _pageSize;

    /// <summary>
    /// Gets the current key-vault generation counter (incremented on every <see cref="RotateMasterKey"/>).
    /// </summary>
    public ulong KeyGeneration => Volatile.Read(ref _keyGeneration);

    /// <summary>
    /// Initializes a new instance of the <see cref="CipherStorageDevice"/> class using a 32-byte <see cref="Bytes32"/> master key.
    /// </summary>
    /// <param name="innerDevice">The underlying storage device to wrap.</param>
    /// <param name="masterKey">The 32-byte master key (KEK) used to unwrap or initialize <c>db.vault</c>.</param>
    /// <param name="options">Optional encryption configuration.</param>
    /// <param name="ownsInnerDevice">Whether disposing this device also disposes <paramref name="innerDevice"/>.</param>
    public CipherStorageDevice(
        IStorageDevice innerDevice,
        Bytes32 masterKey,
        DatabaseEncryptionOptions? options = null,
        bool ownsInnerDevice = false)
        : this(innerDevice, masterKey, options, ownsInnerDevice, rescue: null)
    {
    }

    /// <summary>
    /// Initializes a device that, when <paramref name="rescue"/> is set, only reads: it requires an existing
    /// <c>db.vault</c>, never deletes or migrates anything, refuses writable opens and reports damaged log records
    /// to <paramref name="rescue"/> instead of failing on them. A wrong key still fails.
    /// </summary>
    internal CipherStorageDevice(
        IStorageDevice innerDevice,
        Bytes32 masterKey,
        DatabaseEncryptionOptions? options,
        bool ownsInnerDevice,
        RescueRecorder? rescue)
    {
        ArgumentNullException.ThrowIfNull(innerDevice);
        if (innerDevice is CipherStorageDevice)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.InvalidConfiguration,
                "Cannot wrap a CipherStorageDevice inside another CipherStorageDevice.");
        }

        EncryptionKeyGuards.ValidateMasterKey(masterKey);

        DatabaseEncryptionOptions resolved = options is null ? new() : options.Clone();
        resolved.Validate();

        _inner = innerDevice;
        _ownsInnerDevice = ownsInnerDevice;
        _rescue = rescue;

        try
        {
            if (_inner.FileExists(DatabaseVaultFile.VaultFileName))
            {
                if (rescue is null && _inner.FileExists(DatabaseVaultFile.VaultTempFileName))
                {
                    _inner.DeleteFile(DatabaseVaultFile.VaultTempFileName);
                }

                DatabaseVaultFile.VaultState vault = DatabaseVaultFile.ReadAndUnwrap(_inner, masterKey);
                _dek = vault.Dek;
                _keyGeneration = vault.KeyGeneration;
                _cipherSuite = vault.CipherSuite;
                _pageSize = vault.PageSize;

                if (rescue is null)
                {
                    this.RecoverIncompleteMigration(_dek);
                }
            }
            else if (rescue is not null)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.InvalidConfiguration,
                    $"A rescue open of an encrypted store requires an existing key vault ('{DatabaseVaultFile.VaultFileName}').");
            }
            else
            {
                this.CleanupOrphanMigrationArtifacts();

                List<string> existingFiles = this.CollectNonReservedFiles();
                if (existingFiles.Count == 0)
                {
                    _cipherSuite = resolved.CipherSuite;
                    _pageSize = resolved.PageSize;
                    _keyGeneration = 1UL;
                    _dek = GenerateRandomKey();

                    DatabaseVaultFile.WriteAtomic(_inner, masterKey, _dek, _keyGeneration, _cipherSuite, _pageSize);
                }
                else
                {
                    for (int i = 0; i < existingFiles.Count; i++)
                    {
                        if (EncryptedFileHeader.HasEncryptedMagic(_inner, existingFiles[i]))
                        {
                            throw new DatabaseEncryptionException(
                                DatabaseEncryptionErrorCode.CorruptedVault,
                                $"Encrypted database files exist without a key vault ('{DatabaseVaultFile.VaultFileName}').");
                        }
                    }

                    if (resolved.PlaintextPolicy != DatabasePlaintextPolicy.EncryptInPlace)
                    {
                        throw new DatabaseEncryptionException(
                            DatabaseEncryptionErrorCode.PlaintextMigrationRequired,
                            "Existing unencrypted database files were found without a key vault. Set PlaintextPolicy = DatabasePlaintextPolicy.EncryptInPlace to encrypt them.");
                    }

                    _cipherSuite = resolved.CipherSuite;
                    _pageSize = resolved.PageSize;
                    _keyGeneration = 1UL;
                    _dek = this.MigratePlaintextInPlace(existingFiles, masterKey, _cipherSuite, _pageSize);
                }
            }
        }
        catch
        {
            Bytes32.Wipe(ref _dek);
            if (_ownsInnerDevice)
            {
                _inner.Dispose();
            }

            throw;
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CipherStorageDevice"/> class from a 32-byte key span.
    /// </summary>
    /// <param name="innerDevice">The underlying storage device to wrap.</param>
    /// <param name="masterKey">The 32-byte master key span.</param>
    /// <param name="options">Optional encryption configuration.</param>
    /// <param name="ownsInnerDevice">Whether disposing this device also disposes <paramref name="innerDevice"/>.</param>
    public CipherStorageDevice(
        IStorageDevice innerDevice,
        ReadOnlySpan<byte> masterKey,
        DatabaseEncryptionOptions? options = null,
        bool ownsInnerDevice = false)
        : this(innerDevice, CreateValidatedKey(masterKey), options, ownsInnerDevice)
    {
    }

    /// <inheritdoc/>
    public bool FileExists(string relativePath)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (DatabaseVaultFile.IsReservedFileName(relativePath))
        {
            return false;
        }

        return _inner.FileExists(relativePath);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ListFiles()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        IReadOnlyList<string> raw = _inner.ListFiles();
        List<string> filtered = new(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            string path = raw[i];
            if (!DatabaseVaultFile.IsReservedFileName(path))
            {
                filtered.Add(path);
            }
        }

        return filtered;
    }

    /// <inheritdoc/>
    public void DeleteFile(string relativePath)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (DatabaseVaultFile.IsReservedFileName(relativePath))
        {
            throw new UnauthorizedAccessException($"Access to reserved encryption file '{relativePath}' is denied.");
        }

        _inner.DeleteFile(relativePath);
    }

    /// <inheritdoc/>
    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRelativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRelativePath);

        if (DatabaseVaultFile.IsReservedFileName(sourceRelativePath) ||
            DatabaseVaultFile.IsReservedFileName(destinationRelativePath))
        {
            throw new UnauthorizedAccessException("Access to reserved encryption files is denied.");
        }

        _inner.MoveFile(sourceRelativePath, destinationRelativePath, overwrite);
    }

    /// <inheritdoc/>
    public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (DatabaseVaultFile.IsReservedFileName(relativePath))
        {
            throw new UnauthorizedAccessException($"Access to reserved encryption file '{relativePath}' is denied.");
        }

        if (_rescue is not null && (writable || truncate))
        {
            throw new NotSupportedException("The encrypted store was opened read-only for a rescue open and cannot be modified.");
        }

        Bytes32 dekCopy;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            dekCopy = _dek;
            _ = Interlocked.Increment(ref _openFileCount);
        }

        try
        {
            IStorageFile innerFile = _inner.OpenFile(relativePath, writable, truncate);
            try
            {
                return this.WrapOpenedFile(
                    innerFile,
                    relativePath,
                    writable,
                    truncate,
                    dekCopy,
                    owner: this,
                    ownsInnerFile: true);
            }
            catch
            {
                innerFile.Dispose();
                throw;
            }
        }
        catch
        {
            this.NotifyFileClosed();
            throw;
        }
        finally
        {
            Bytes32.Wipe(ref dekCopy);
        }
    }

    /// <summary>
    /// Rotates the master key (KEK) protecting <c>db.vault</c>, optionally generating a fresh DEK and re-encrypting all stored files.
    /// </summary>
    /// <param name="newMasterKey">The new 32-byte master key.</param>
    /// <param name="reencryptFiles">
    /// <see langword="false"/> (default) to re-wrap the existing DEK in <c>db.vault</c> atomically;
    /// <see langword="true"/> to generate a brand-new DEK and re-encrypt every database file (requires no open file handles).
    /// </param>
    public void RotateMasterKey(Bytes32 newMasterKey, bool reencryptFiles = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EncryptionKeyGuards.ValidateMasterKey(newMasterKey);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ulong nextGeneration = checked(_keyGeneration + 1UL);

            if (!reencryptFiles)
            {
                DatabaseVaultFile.WriteAtomic(_inner, newMasterKey, _dek, nextGeneration, _cipherSuite, _pageSize);
                _keyGeneration = nextGeneration;
                return;
            }

            if (Volatile.Read(ref _openFileCount) != 0)
            {
                throw new InvalidOperationException(
                    "Cannot perform full DEK re-encryption while encrypted file handles are open.");
            }

            List<string> files = this.CollectNonReservedFiles();
            Bytes32 newDek = GenerateRandomKey();
            List<string> tempFiles = new(files.Count);

            try
            {
                // Phase 1: Re-encrypt every file with newDek into *.encmig.tmp.
                for (int i = 0; i < files.Count; i++)
                {
                    string file = files[i];
                    string tempName = file + DatabaseVaultFile.MigrationTempSuffix;
                    tempFiles.Add(tempName);

                    using IStorageFile srcInner = _inner.OpenFile(file, writable: false);
                    using IStorageFile srcCipher = this.WrapOpenedFile(
                        srcInner,
                        file,
                        writable: false,
                        truncate: false,
                        _dek,
                        owner: null,
                        ownsInnerFile: false);

                    using IStorageFile dstInner = _inner.OpenFile(tempName, writable: true, truncate: true);
                    using IStorageFile dstCipher = this.WrapOpenedFile(
                        dstInner,
                        tempName,
                        writable: true,
                        truncate: true,
                        newDek,
                        owner: null,
                        ownsInnerFile: false);

                    CopyStream(srcCipher, dstCipher);
                    dstCipher.Flush(flushToDisk: true);
                }

                // Phase 2: Atomically commit db.vault with the new master key and new DEK.
                DatabaseVaultFile.WriteAtomic(_inner, newMasterKey, newDek, nextGeneration, _cipherSuite, _pageSize);
                Bytes32.Wipe(ref _dek);
                _dek = newDek;
                newDek = default;
                _keyGeneration = nextGeneration;

                // Phase 3: Promote all *.encmig.tmp files over their targets.
                for (int i = 0; i < files.Count; i++)
                {
                    _inner.MoveFile(tempFiles[i], files[i], overwrite: true);
                }
            }
            catch
            {
                Bytes32.Wipe(ref newDek);
                if (_keyGeneration != nextGeneration)
                {
                    for (int i = 0; i < tempFiles.Count; i++)
                    {
                        if (_inner.FileExists(tempFiles[i]))
                        {
                            _inner.DeleteFile(tempFiles[i]);
                        }
                    }
                }

                throw;
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            Bytes32.Wipe(ref _dek);
        }

        if (_ownsInnerDevice)
        {
            _inner.Dispose();
        }
    }

    internal void NotifyFileClosed()
        => _ = Interlocked.Decrement(ref _openFileCount);

    internal IStorageDevice GetInnerDeviceForVerification()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _inner;
    }

    private IStorageFile WrapOpenedFile(
        IStorageFile innerFile,
        string relativePath,
        bool writable,
        bool truncate,
        Bytes32 dek,
        CipherStorageDevice? owner,
        bool ownsInnerFile)
    {
        bool forceNew = writable && truncate;
        if (!forceNew && innerFile.Length >= 4L)
        {
            Span<byte> magic = stackalloc byte[4];
            if (innerFile.ReadAt(0L, magic) == 4 && CipherAppendLogFile.HasAppendMagic(magic))
            {
                return new CipherAppendLogFile(
                    innerFile,
                    owner,
                    writable,
                    dek,
                    _cipherSuite,
                    forceInitializeNew: false,
                    ownsInnerFile,
                    _rescue,
                    relativePath);
            }

            if (writable &&
                DatabaseVaultFile.IsWalSegmentFileName(relativePath) &&
                magic.IndexOfAnyExcept((byte)0) < 0 &&
                StorageFileIO.IsAllZero(innerFile))
            {
                return new CipherAppendLogFile(
                    innerFile,
                    owner,
                    writable,
                    dek,
                    _cipherSuite,
                    forceInitializeNew: false,
                    ownsInnerFile,
                    _rescue,
                    relativePath);
            }

            return new CipherStorageFile(
                innerFile,
                owner,
                writable,
                dek,
                _cipherSuite,
                _pageSize,
                forceInitializeNew: false,
                ownsInnerFile);
        }

        if (DatabaseVaultFile.IsWalSegmentFileName(relativePath))
        {
            return new CipherAppendLogFile(
                innerFile,
                owner,
                writable,
                dek,
                _cipherSuite,
                forceInitializeNew: forceNew,
                ownsInnerFile,
                _rescue,
                relativePath);
        }

        return new CipherStorageFile(
            innerFile,
            owner,
            writable,
            dek,
            _cipherSuite,
            _pageSize,
            forceInitializeNew: forceNew,
            ownsInnerFile);
    }

    private static Bytes32 CreateValidatedKey(ReadOnlySpan<byte> masterKey)
    {
        EncryptionKeyGuards.ValidateMasterKey(masterKey);
        return new Bytes32(masterKey);
    }

    private static Bytes32 GenerateRandomKey()
    {
        Span<byte> raw = stackalloc byte[Bytes32.Size];
        try
        {
            Csprng.Fill(raw);
            return new Bytes32(raw);
        }
        finally
        {
            MemorySecurity.ZeroMemory(raw);
        }
    }

    private static void CopyStream(IStorageFile source, IStorageFile destination)
    {
        long total = source.Length;
        byte[] buffer = BufferLease.ByteArrayPool.Rent(MigrationCopyChunkSize);
        try
        {
            long offset = 0L;
            while (offset < total)
            {
                int toRead = (int)Math.Min(MigrationCopyChunkSize, total - offset);
                int read = source.ReadAt(offset, buffer.AsSpan(0, toRead));
                if (read == 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream during encrypted file copy.");
                }

                destination.WriteAt(offset, buffer.AsSpan(0, read));
                offset += read;

                // Source bytes are already durable: mark each copied chunk as synced so recovery
                // can tell later damage from an unflushed tail.
                destination.Flush(flushToDisk: true);
            }
        }
        finally
        {
            MemorySecurity.ZeroMemory(buffer.AsSpan(0, MigrationCopyChunkSize));
            BufferLease.ByteArrayPool.Return(buffer);
        }
    }

    private List<string> CollectNonReservedFiles()
    {
        IReadOnlyList<string> all = _inner.ListFiles();
        List<string> result = new(all.Count);
        for (int i = 0; i < all.Count; i++)
        {
            if (!DatabaseVaultFile.IsReservedFileName(all[i]))
            {
                result.Add(all[i]);
            }
        }

        return result;
    }

    private void RecoverIncompleteMigration(Bytes32 dek)
    {
        IReadOnlyList<string> all = _inner.ListFiles();
        for (int i = 0; i < all.Count; i++)
        {
            string name = all[i];
            if (!name.EndsWith(DatabaseVaultFile.MigrationTempSuffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (EncryptedFileHeader.TryValidateHeaderWithDek(_inner, name, dek))
            {
                string targetName = name[..^DatabaseVaultFile.MigrationTempSuffix.Length];
                if (targetName.Length == 0)
                {
                    _inner.DeleteFile(name);
                    continue;
                }

                _inner.MoveFile(name, targetName, overwrite: true);
            }
            else
            {
                _inner.DeleteFile(name);
            }
        }
    }

    private void CleanupOrphanMigrationArtifacts()
    {
        IReadOnlyList<string> all = _inner.ListFiles();
        for (int i = 0; i < all.Count; i++)
        {
            string name = all[i];
            if (string.Equals(name, DatabaseVaultFile.VaultTempFileName, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(DatabaseVaultFile.MigrationTempSuffix, StringComparison.OrdinalIgnoreCase))
            {
                _inner.DeleteFile(name);
            }
        }
    }

    private Bytes32 MigratePlaintextInPlace(
        List<string> plaintextFiles,
        Bytes32 masterKey,
        CipherSuiteType suite,
        int pageSize)
    {
        Bytes32 newDek = GenerateRandomKey();
        List<string> tempFiles = new(plaintextFiles.Count);
        bool vaultCommitted = false;

        try
        {
            // Phase 1: Encrypt each plaintext file into *.encmig.tmp.
            for (int i = 0; i < plaintextFiles.Count; i++)
            {
                string srcName = plaintextFiles[i];
                string tempName = srcName + DatabaseVaultFile.MigrationTempSuffix;
                tempFiles.Add(tempName);

                using IStorageFile srcFile = _inner.OpenFile(srcName, writable: false);
                using IStorageFile dstInner = _inner.OpenFile(tempName, writable: true, truncate: true);
                using IStorageFile dstCipher = this.WrapOpenedFile(
                    dstInner,
                    tempName,
                    writable: true,
                    truncate: true,
                    newDek,
                    owner: null,
                    ownsInnerFile: false);

                CopyStream(srcFile, dstCipher);
                dstCipher.Flush(flushToDisk: true);
            }

            // Phase 2: Commit db.vault atomically.
            DatabaseVaultFile.WriteAtomic(_inner, masterKey, newDek, 1UL, suite, pageSize);
            vaultCommitted = true;

            // Phase 3: Promote all *.encmig.tmp files over plaintext originals.
            for (int i = 0; i < plaintextFiles.Count; i++)
            {
                _inner.MoveFile(tempFiles[i], plaintextFiles[i], overwrite: true);
            }

            return newDek;
        }
        catch
        {
            Bytes32.Wipe(ref newDek);
            if (!vaultCommitted)
            {
                for (int i = 0; i < tempFiles.Count; i++)
                {
                    if (_inner.FileExists(tempFiles[i]))
                    {
                        _inner.DeleteFile(tempFiles[i]);
                    }
                }
            }

            throw;
        }
    }
}
