// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Reflection;
using Nalix.Abstractions.Networking.Packets;

namespace Nalix.Tunneling.Tests.TestSupport;

/// <summary>
/// Wraps a boxed <c>PacketHandler&lt;IPacket&gt;</c> descriptor resolved via reflection
/// so tests do not depend on internal runtime types.
/// </summary>
internal readonly struct ResolvedHandler
{
    internal ResolvedHandler(object descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        this.Descriptor = descriptor;
    }

    internal object Descriptor { get; }

    public PacketMetadata Metadata
    {
        get
        {
            FieldInfo metadataField = this.Descriptor.GetType().GetField("Metadata", BindingFlags.Instance | BindingFlags.Public)!;
            return (PacketMetadata)metadataField.GetValue(this.Descriptor)!;
        }
    }

    public object? Instance
    {
        get
        {
            FieldInfo instanceField = this.Descriptor.GetType().GetField("Instance", BindingFlags.Instance | BindingFlags.Public)!;
            return instanceField.GetValue(this.Descriptor);
        }
    }
}
