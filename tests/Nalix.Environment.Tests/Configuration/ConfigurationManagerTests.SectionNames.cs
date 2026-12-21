// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Environment.Configuration;
using Nalix.Environment.Configuration.Binding;
using Xunit;

namespace Nalix.Environment.Tests.Configuration;

public sealed partial class ConfigurationManagerTests
{
    [Fact]
    public void Get_WhenClassNameIsOnlyASuffix_BindsFromTheSectionOfThatName()
    {
        string filePath = this.WriteConfigFile(
            "suffix-only.ini",
            """
            [Settings]
            Number = 5
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        // Trimming "Settings" off a class named Settings left an empty section name, which cannot be read.
        Assert.Equal(5, manager.Get<Settings>().Number);
    }

    /// <summary>
    /// Represents a configuration whose name is only a trimmed suffix, bound from the <c>[Settings]</c> section.
    /// </summary>
    public sealed partial class Settings : ConfigurationLoader
    {
        /// <summary>
        /// Gets or sets a value whose declared default is 1.
        /// </summary>
        public int Number { get; set; } = 1;
    }
}
