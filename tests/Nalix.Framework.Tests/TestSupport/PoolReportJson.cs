// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.IO;
using System.Text.Json;
using Nalix.Framework.Memory.Objects;

namespace Nalix.Framework.Tests.TestSupport;

internal static class PoolReportJson
{
    public static JsonDocument Read(ObjectPoolManager manager)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            manager.WriteReportData(writer);
        }

        return JsonDocument.Parse(stream.ToArray());
    }
}
