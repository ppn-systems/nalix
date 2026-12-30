// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Tests.Serialization;

public sealed class ChangeBatchFormatTests
{
    [Fact]
    public void WriteEntry_WithReadEntry_RoundTripsEntries()
    {
        TestPlayerRow row = new() { Id = 5UL, Username = "charlie", ZoneId = 3U };
        int rowLen = TestPlayerRow.GetSerializedSize(in row);
        byte[] buffer = new byte[ChangeBatchFormat.EntryHeaderSize + rowLen];

        DataWriter writer = new(buffer);
        ChangeBatchFormat.WriteEntryHeader(ref writer, TestPlayerRow.Schema.Id, ChangeAction.Insert, rowLen);
        TestPlayerRow.Write(ref writer, in row);

        DataReader reader = new(buffer);
        Assert.True(ChangeBatchFormat.TryReadEntrySpan(
            ref reader,
            buffer,
            out TableId tableId,
            out ChangeAction action,
            out ReadOnlySpan<byte> rowBytes));

        Assert.Equal(TestPlayerRow.Schema.Id, tableId);
        Assert.Equal(ChangeAction.Insert, action);

        DataReader rowReader = new(rowBytes);
        TestPlayerRow decoded = TestPlayerRow.Read(ref rowReader);
        Assert.Equal(row.Id, decoded.Id);
        Assert.Equal(row.Username, decoded.Username);

        Assert.False(ChangeBatchFormat.TryReadEntrySpan(ref reader, buffer, out _, out _, out _));
    }
}
