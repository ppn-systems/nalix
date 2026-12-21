// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.IO;
using Nalix.Environment.Configuration;
using Xunit;

namespace Nalix.Environment.Tests.Configuration;

public sealed partial class ConfigurationManagerTests
{
    [Fact]
    public void UpdateValue_BeforeTheFirstGet_IsWrittenAndRead()
    {
        string filePath = this.WriteConfigFile(
            "update-before-get.ini",
            """
            [Sample]
            Number = 5
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        // Nothing has read the file yet; the update must not be dropped.
        manager.UpdateValue<SampleConfig>("Number", 9);
        manager.Flush();

        Assert.Equal(9, manager.Get<SampleConfig>().Number);
        Assert.Contains("Number = 9", File.ReadAllText(filePath), System.StringComparison.Ordinal);
    }
}
