// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    /// <summary>
    /// Applies every intact commit behind a gap of a log that is opened for rescue. The result is not a state the store ever had.
    /// A segment whose schema directory is damaged is passed over, because its rows cannot be decoded safely.
    /// </summary>
    private void SalvageCommits(
        List<SegmentRecord> segments,
        int firstSegment,
        ulong recoveredLsn,
        WalOperationCallback onSalvagedOperation,
        RescueRecorder rescue)
    {
        for (int i = firstSegment; i < segments.Count; i++)
        {
            SegmentRecord segment = segments[i];
            try
            {
                using IStorageFile file = this.OpenSegmentForRecovery(segment.FileName, writable: false);
                SegmentPreamble preamble = this.ReadPreamble(file, segment);
                if (preamble.State != PreambleState.Valid || preamble.Schemas is null)
                {
                    continue;
                }

                long length = file.Length;
                long cursor = preamble.End;
                while (cursor >= 0L)
                {
                    if (!TryReadFrame(file, segment.BaseLsn.Value, cursor, length, out CommitFrame frame, out byte[] buffer, out _))
                    {
                        cursor = StorageFileIO.IndexOf(file, cursor + 1L, length, CommitMagic);
                        continue;
                    }

                    try
                    {
                        if (frame.Lsn > recoveredLsn)
                        {
                            ReplayFrame(
                                buffer.AsSpan(CommitHeaderSize, frame.PayloadLength),
                                frame,
                                segment.FileName,
                                preamble.Schemas,
                                onSalvagedOperation,
                                onPrepareBatchOperation: null,
                                onCommitBatchOperation: null);
                            rescue.NoteSalvagedCommit();
                        }
                    }
                    finally
                    {
                        BufferLease.ByteArrayPool.Return(buffer);
                    }

                    cursor += frame.TotalLength;
                }
            }
            catch (Exception ex) when (RescueRecorder.IsPassedOver(ex))
            {
                // The gap that led here is already in the report, and it counts every commit behind it as lost.
            }
        }
    }
}
