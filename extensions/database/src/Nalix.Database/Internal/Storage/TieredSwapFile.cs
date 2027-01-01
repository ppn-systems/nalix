// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.ExceptionServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Single append-and-reuse swap segment (<c>tier_swap.swp</c>) holding every evicted
/// <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> page of a data source.
/// </summary>
/// <remarks>
/// Records are placed in slots of whole blocks; a page re-evicted with a payload that still fits keeps its slot,
/// otherwise the old slot returns to a per-size free list. Released slots are not overwritten. The file is scratch space:
/// it is never fsynced and is deleted on open, on dispose and by a purging checkpoint, so no crash-consistency metadata
/// is persisted.
/// <para>
/// A slot is always written as a whole, and a block is never smaller than a page of an encrypted file. So a write that is cut
/// off damages no other slot, and nothing ever reads what it left behind. Its slot is given up.
/// </para>
/// </remarks>
internal sealed class TieredSwapFile(IStorageDevice device)
{
    public const string FileName = "tier_swap.swp";

    /// <summary>
    /// One of these is used at a time. A key rotation moves the slots to another one, and a name that another program holds is
    /// passed over.
    /// </summary>
    private static readonly string[] s_fileNames = [FileName, "tier_swap2.swp", "tier_swap3.swp", "tier_swap4.swp"];

    private const int MinBlockSize = 4096;

    private readonly IStorageDevice _device = device;
    private readonly int _blockSize = device is CipherStorageDevice cipher ? Math.Max(MinBlockSize, cipher.PageSize) : MinBlockSize;
    private readonly Lock _gate = new();
    private readonly Dictionary<ulong, SwapSlot> _slots = [];
    private readonly Dictionary<int, Stack<long>> _freeSlots = [];
    private string _activeName = FileName;
    private IStorageFile? _file;
    private long _endOffset;
    private long _writtenEnd;

    /// <summary>
    /// Writes <paramref name="record"/> as the current swap image of the given page, reusing its slot when it fits.
    /// </summary>
    public void Write(TableId tableId, uint pageId, ReadOnlySpan<byte> record)
    {
        ulong key = GetKey(tableId, pageId);
        int blocks = (record.Length + _blockSize - 1) / _blockSize;
        lock (_gate)
        {
            IStorageFile file = this.EnsureFile();
            bool hadSlot = _slots.Remove(key, out SwapSlot old);
            bool keepsSlot = hadSlot && old.Blocks >= blocks;
            SwapSlot slot = keepsSlot
                ? old with { Length = record.Length }
                : new SwapSlot(this.AllocateSlot(blocks), blocks, record.Length);
            if (hadSlot && !keepsSlot)
            {
                this.ReturnSlot(old);
            }

            try
            {
                WriteSlot(file, slot, record, _blockSize);
            }
            catch
            {
                this.AbandonSlot(slot);
                throw;
            }

            _slots[key] = slot;
            _writtenEnd = Math.Max(_writtenEnd, _endOffset);
        }
    }

    /// <summary>
    /// Reads the swap image of the given page into a pooled buffer that the caller must return to
    /// <see cref="BufferLease.ByteArrayPool"/>.
    /// </summary>
    public byte[] RentRead(TableId tableId, uint pageId, out int length)
    {
        ulong key = GetKey(tableId, pageId);
        lock (_gate)
        {
            if (!_slots.TryGetValue(key, out SwapSlot slot))
            {
                throw new DatabaseCorruptionException($"Tiered swap image for table {tableId.Value} page {pageId} is missing.");
            }

            IStorageFile file = this.EnsureFile();
            length = slot.Length;
            return ReadSlot(file, slot) ??
                throw new DatabaseCorruptionException($"Tiered swap image for table {tableId.Value} page {pageId} is truncated.");
        }
    }

    /// <summary>
    /// Releases the slot of the given page so it can be reused by later evictions.
    /// </summary>
    public void Release(TableId tableId, uint pageId)
    {
        lock (_gate)
        {
            if (_slots.Remove(GetKey(tableId, pageId), out SwapSlot slot))
            {
                this.ReturnSlot(slot);
            }
        }
    }

    /// <summary>
    /// Closes the segment, forgets every slot, and deletes the file from the device. The instance stays usable.
    /// </summary>
    /// <remarks>A file that another program holds stays for now. It is not used, and the next call deletes it.</remarks>
    public void Clear()
    {
        lock (_gate)
        {
            _ = this.ClearCore();
        }
    }

    /// <summary>
    /// Deletes the file when no page has its current content in it. Free slots still hold the bytes of earlier evictions,
    /// so this is what removes deleted rows from the segment while the store stays open.
    /// </summary>
    /// <returns><see langword="true"/> when no swap file is left; <see langword="false"/> when a page still needs it.</returns>
    public bool TryClearUnused()
    {
        lock (_gate)
        {
            if (_slots.Count > 0)
            {
                return false;
            }

            this.ClearCore()?.Throw();
            return true;
        }
    }

    /// <summary>
    /// Closes the file so that a full key rotation can encrypt it again. The next read or write reopens it.
    /// </summary>
    /// <remarks>
    /// The current slots are first copied to a new file, or the file is deleted when there are none. What failed writes left in
    /// the old one, possibly a torn header, could not be decrypted and would stop the rotation.
    /// </remarks>
    public void SuspendFile()
    {
        lock (_gate)
        {
            if (_slots.Count > 0)
            {
                this.MoveSlotsToNewFile();
                _file?.Dispose();
                _file = null;
                this.DeleteFilesExcept(_activeName)?.Throw();
                return;
            }

            this.ClearCore()?.Throw();
        }
    }

    private void MoveSlotsToNewFile()
    {
        string newName;
        Dictionary<ulong, SwapSlot> moved = new(_slots.Count);
        long endOffset = 0L;
        IStorageFile source = this.EnsureFile();
        IStorageFile? target = null;
        try
        {
            target = this.OpenNewFile(exceptName: _activeName, out newName);
            foreach ((ulong key, SwapSlot slot) in _slots)
            {
                byte[] record = ReadSlot(source, slot) ??
                    throw new DatabaseCorruptionException($"Tiered swap file is truncated at offset {slot.Offset}.");
                try
                {
                    SwapSlot copy = slot with { Offset = endOffset };
                    WriteSlot(target, copy, record.AsSpan(0, slot.Length), _blockSize);
                    moved.Add(key, copy);
                    endOffset += (long)slot.Blocks * _blockSize;
                }
                finally
                {
                    BufferLease.ByteArrayPool.Return(record);
                }
            }
        }
        catch
        {
            target?.Dispose();
            throw;
        }

        source.Dispose();
        _file = target;
        _activeName = newName;
        _endOffset = endOffset;
        _writtenEnd = endOffset;
        _freeSlots.Clear();
        foreach ((ulong key, SwapSlot slot) in moved)
        {
            _slots[key] = slot;
        }
    }

    /// <returns>The first failure to delete a file, or <see langword="null"/> when no file is left.</returns>
    private ExceptionDispatchInfo? ClearCore()
    {
        _slots.Clear();
        _freeSlots.Clear();
        _endOffset = 0L;
        _writtenEnd = 0L;
        _file?.Dispose();
        _file = null;

        return this.DeleteFilesExcept(keptName: null);
    }

    private ExceptionDispatchInfo? DeleteFilesExcept(string? keptName)
    {
        ExceptionDispatchInfo? failure = null;
        foreach (string name in s_fileNames)
        {
            try
            {
                if (name != keptName && _device.FileExists(name))
                {
                    _device.DeleteFile(name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        return failure;
    }

    private IStorageFile EnsureFile()
        => _file ??= _endOffset == 0L
            ? this.OpenNewFile(exceptName: null, out _activeName)
            : _device.OpenFile(_activeName, writable: true);

    /// <summary>Opens the first file that is free and empties it.</summary>
    private IStorageFile OpenNewFile(string? exceptName, out string openedName)
    {
        ExceptionDispatchInfo? failure = null;
        foreach (string name in s_fileNames)
        {
            if (name == exceptName)
            {
                continue;
            }

            try
            {
                IStorageFile file = _device.OpenFile(name, writable: true, truncate: true);
                openedName = name;
                return file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        failure!.Throw();
        throw failure.SourceException;
    }

    private long AllocateSlot(int blocks)
    {
        if (_freeSlots.TryGetValue(blocks, out Stack<long>? free) && free.TryPop(out long reused))
        {
            return reused;
        }

        long offset = _endOffset;
        _endOffset += (long)blocks * _blockSize;
        return offset;
    }

    private void ReturnSlot(SwapSlot slot)
    {
        if (!_freeSlots.TryGetValue(slot.Blocks, out Stack<long>? free))
        {
            free = new Stack<long>();
            _freeSlots[slot.Blocks] = free;
        }

        free.Push(slot.Offset);
    }

    /// <summary>
    /// Forgets a slot whose write failed. It is not used again while the file exists, because a bad place on the medium would
    /// fail every later eviction too. Space that was never written (a full disk) is taken back, so retries do not add up.
    /// </summary>
    private void AbandonSlot(SwapSlot slot)
    {
        if (slot.Offset >= _writtenEnd)
        {
            _endOffset = slot.Offset;
        }
    }

    private static void WriteSlot(IStorageFile file, SwapSlot slot, ReadOnlySpan<byte> record, int blockSize)
    {
        int length = slot.Blocks * blockSize;
        byte[] buffer = BufferLease.ByteArrayPool.Rent(length);
        try
        {
            record.CopyTo(buffer);
            buffer.AsSpan(record.Length, length - record.Length).Clear();
            file.WriteAt(slot.Offset, buffer.AsSpan(0, length));
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(buffer);
        }
    }

    /// <summary>Reads the record of a slot into a pooled buffer, or returns <see langword="null"/> when the file is too short.</summary>
    private static byte[]? ReadSlot(IStorageFile file, SwapSlot slot)
    {
        byte[] buffer = BufferLease.ByteArrayPool.Rent(slot.Length);
        bool complete = false;
        try
        {
            complete = file.ReadAt(slot.Offset, buffer.AsSpan(0, slot.Length)) == slot.Length;
            return complete ? buffer : null;
        }
        finally
        {
            if (!complete)
            {
                BufferLease.ByteArrayPool.Return(buffer);
            }
        }
    }

    private static ulong GetKey(TableId tableId, uint pageId) => ((ulong)tableId.Value << 32) | pageId;

    private readonly record struct SwapSlot(long Offset, int Blocks, int Length);
}
