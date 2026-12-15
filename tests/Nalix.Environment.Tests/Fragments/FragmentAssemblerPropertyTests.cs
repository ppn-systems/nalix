// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using FsCheck;
using FsCheck.Fluent;
using Nalix.Environment.Fragments;

namespace Nalix.Environment.Tests.Fragments;

[Trait("Category", "Fuzz")]
public sealed class FragmentAssemblerPropertyTests
{
    [Fact]
    public void ReadFrom_ArbitraryBytes_NeverThrowsUnexpectedException()
    {
        Property property = Prop.ForAll<byte[]>(raw =>
        {
            byte[] input = raw ?? [];
            try
            {
                FragmentHeader header = FragmentHeader.ReadFrom(input);
                return header.IsLast == ((header.Flags & 0x01) != 0);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidDataException)
            {
                return true;
            }
        });

        Check.One(Config.QuickThrowOnFailure, property);
    }

    [Fact]
    public void WriteToAndReadFrom_ArbitraryFields_RoundTripsExactHeader()
    {
        Property property = Prop.ForAll<ushort, ushort, (ushort, bool)>((streamId, chunkIndex, tail) =>
        {
            ushort totalChunks = tail.Item1;
            bool isLast = tail.Item2;
            FragmentHeader original = new(streamId, chunkIndex, totalChunks, isLast);
            byte[] wire = new byte[FragmentHeader.WireSize];
            original.WriteTo(wire);

            FragmentHeader decoded = FragmentHeader.ReadFrom(wire);
            return decoded == original
                && decoded.StreamId == streamId
                && decoded.ChunkIndex == chunkIndex
                && decoded.TotalChunks == totalChunks
                && decoded.IsLast == isLast;
        });

        Check.One(Config.QuickThrowOnFailure, property);
    }

    [Fact]
    public void Add_ArbitraryRawFrames_NeverCrashesOrLeaks()
    {
        Property property = Prop.ForAll<byte[][]>(frames =>
        {
            byte[][] inputs = frames ?? [];
            using FragmentAssembler assembler = new()
            {
                MaxOpenStreams = 8,
                MaxStreamBytes = 4096
            };

            foreach (byte[] frame in inputs)
            {
                if (frame is null)
                {
                    continue;
                }

                try
                {
                    FragmentHeader header = FragmentHeader.ReadFrom(frame);
                    ReadOnlySpan<byte> body = frame.AsSpan(FragmentHeader.WireSize);
                    FragmentAssemblyResult? result = assembler.Add(in header, body, out _);
                    result?.Lease.Dispose();
                }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidDataException)
                {
                    // Expected rejection for malformed or out-of-order untrusted input.
                }
            }

            return assembler.OpenStreamCount <= assembler.MaxOpenStreams;
        });

        Check.One(Config.QuickThrowOnFailure, property);
    }

    [Fact]
    public void Add_SplitArbitraryPayload_ReassemblesExactBytes()
    {
        Property property = Prop.ForAll<byte[], byte>((rawPayload, rawChunkCount) =>
        {
            byte[] payload = rawPayload ?? [];
            if (payload.Length == 0)
            {
                return true;
            }

            int chunkCount = Math.Min(payload.Length, (rawChunkCount % 8) + 1);
            int baseChunkSize = payload.Length / chunkCount;
            int remainder = payload.Length % chunkCount;

            using FragmentAssembler assembler = new()
            {
                MaxOpenStreams = 4,
                MaxStreamBytes = Math.Max(4096, payload.Length + 64)
            };

            int offset = 0;
            FragmentAssemblyResult? assembled = null;

            try
            {
                for (int i = 0; i < chunkCount; i++)
                {
                    int size = baseChunkSize + (i < remainder ? 1 : 0);
                    bool isLast = i == chunkCount - 1;
                    FragmentHeader header = new(1, (ushort)i, (ushort)chunkCount, isLast);
                    ReadOnlySpan<byte> slice = payload.AsSpan(offset, size);
                    offset += size;

                    assembled = assembler.Add(in header, slice, out bool evicted);
                    if (evicted)
                    {
                        return false;
                    }
                }

                return assembled is not null
                    && assembled.Value.Span.SequenceEqual(payload)
                    && assembler.OpenStreamCount == 0;
            }
            finally
            {
                assembled?.Lease.Dispose();
            }
        });

        Check.One(Config.QuickThrowOnFailure, property);
    }
}
