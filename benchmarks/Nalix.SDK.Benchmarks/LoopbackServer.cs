// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.ProtocolFrames;

namespace Nalix.SDK.Benchmarks;

/// <summary>
/// The peer of the loopback rows, run in its own process: a raw socket that echoes every byte. A Control frame of type
/// <see cref="FloodType"/> with sequence id <see cref="FloodSequence"/> is answered with <see cref="FloodFrames"/>
/// TimeSync frames first, and a frame with opcode <see cref="SinkOpCode"/> is not echoed.
/// </summary>
internal static class LoopbackServer
{
    internal const ushort FloodSequence = 65_535;
    internal const int FloodFrames = 200_000;
    internal const ushort SinkOpCode = 0xFFFE;
    internal const ControlType FloodType = ControlType.NONE;

    internal static void Run()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port);

        // The parent closes standard input to stop the server, also when it dies.
        _ = Task.Run(() =>
        {
            _ = Console.In.ReadLine();
            System.Environment.Exit(0);
        });

        while (true)
        {
            Socket socket = listener.AcceptSocket();
            new Thread(() => Serve(socket)) { IsBackground = true }.Start();
        }
    }

    private static void Serve(Socket socket)
    {
        using (socket)
        {
            socket.NoDelay = true;
            byte[] buffer = new byte[256 * 1024];
            byte[] flood = Flood();
            int filled = 0;

            while (true)
            {
                int read;
                try
                {
                    read = socket.Receive(buffer.AsSpan(filled));
                }
                catch (SocketException)
                {
                    return;
                }

                if (read == 0)
                {
                    return;
                }

                filled += read;

                // Whole frames only, so a flood request is seen.
                int offset = 0;
                int echoFrom = 0;
                while (filled - offset >= 2)
                {
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset));
                    if (length > filled - offset)
                    {
                        break;
                    }

                    ReadOnlySpan<byte> frame = buffer.AsSpan(offset + 2, length - 2);
                    ushort opCode = BinaryPrimitives.ReadUInt16LittleEndian(frame);
                    if (opCode == SinkOpCode)
                    {
                        Send(socket, buffer.AsSpan(echoFrom, offset - echoFrom));
                        echoFrom = offset + length;
                    }
                    else if (opCode == Control.StaticOpCode && IsFloodRequest(frame))
                    {
                        Send(socket, buffer.AsSpan(echoFrom, offset - echoFrom));
                        Send(socket, flood);
                        echoFrom = offset;
                    }

                    offset += length;
                }

                Send(socket, buffer.AsSpan(echoFrom, offset - echoFrom));
                buffer.AsSpan(offset, filled - offset).CopyTo(buffer);
                filled -= offset;
            }
        }
    }

    // The type as well as the sequence id: ordinary requests reach every sequence id, this one among them.
    private static bool IsFloodRequest(ReadOnlySpan<byte> frame)
    {
        if (BinaryPrimitives.ReadUInt16LittleEndian(frame[(int)PacketHeaderOffset.SequenceId..]) != FloodSequence)
        {
            return false;
        }

        using Control control = Control.Deserialize(frame);
        return control.Type == FloodType;
    }

    private static byte[] Flood()
    {
        using TimeSync packet = new();
        byte[] body = packet.Serialize();
        byte[] flood = new byte[FloodFrames * (body.Length + 2)];
        for (int i = 0; i < FloodFrames; i++)
        {
            Span<byte> frame = flood.AsSpan(i * (body.Length + 2));
            BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)(body.Length + 2));
            body.CopyTo(frame[2..]);
        }

        return flood;
    }

    private static void Send(Socket socket, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            data = data[socket.Send(data)..];
        }
    }
}
