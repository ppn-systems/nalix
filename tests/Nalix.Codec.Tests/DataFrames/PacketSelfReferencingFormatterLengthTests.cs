// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketSelfReferencingFormatterLengthTests
{
    [Fact]
    public void Length_WhenPacketHoldsTreeOfSelfReferencingNodes_MatchesSerializedByteCount()
    {
        TreePacket packet = new()
        {
            Root = new TreeNode
            {
                Id = 1,
                Name = "root",
                Children =
                [
                    new TreeNode { Id = 2, Name = "left" },
                    new TreeNode { Id = 3, Name = "right", Children = [new TreeNode { Id = 4, Name = "leaf" }] }
                ]
            }
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);

        TreePacket result = TreePacket.Deserialize(bytes);
        Assert.NotNull(result);
        Assert.Equal(1, result.Root.Id);
        Assert.Equal(2, result.Root.Children.Count);
        Assert.Equal("right", result.Root.Children[1].Name);
        Assert.Equal(4, result.Root.Children[1].Children[0].Id);
        Assert.Equal("leaf", result.Root.Children[1].Children[0].Name);
    }

    [GenerateFormatter]
    public sealed class TreeNode
    {
        public static TreeNode Create() => new();

        [SerializeOrder(0)]
        public int Id { get; set; }

        [SerializeOrder(1)]
        public string Name { get; set; } = string.Empty;

        [SerializeOrder(2)]
        public List<TreeNode> Children { get; set; } = [];
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class TreePacket : PacketBase<TreePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9993;

        [SerializeOrder(0)]
        public TreeNode Root { get; set; } = new();
    }
}
