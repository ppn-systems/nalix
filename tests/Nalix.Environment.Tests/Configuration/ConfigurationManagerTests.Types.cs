// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Environment.Tests.Configuration;

public sealed partial class ConfigurationManagerTests
{
    /// <summary>
    /// Represents a configuration whose property declares a default other than the type's zero value.
    /// </summary>
    public sealed partial class DefaultedSampleConfig : ConfigurationLoader
    {
        /// <summary>
        /// Gets or sets a value whose declared default is 25.
        /// </summary>
        public int Limit { get; set; } = 25;
    }

    /// <summary>
    /// Represents a configuration whose date default carries milliseconds and a UTC kind.
    /// </summary>
    public sealed partial class DatedSampleConfig : ConfigurationLoader
    {
        /// <summary>
        /// Gets or sets a date whose declared default is 2024-01-02 03:04:05.678 UTC.
        /// </summary>
        public System.DateTime Since { get; set; } = new(2024, 1, 2, 3, 4, 5, 678, System.DateTimeKind.Utc);
    }

    /// <summary>
    /// Represents a sample configuration used to validate scalar value binding.
    /// </summary>
    /// <remarks>
    /// Bound from the <c>[Sample]</c> section in the configuration file.
    /// </remarks>
    public sealed partial class SampleConfig : ConfigurationLoader
    {
        /// <summary>
        /// Gets or sets the numeric value used by the test configuration.
        /// </summary>
        public int Number { get; set; }

        /// <summary>
        /// Gets or sets the text value used by the test configuration.
        /// </summary>
        public string Message { get; set; } = string.Empty;
    }

    public sealed partial class ValidatedSampleConfig : ConfigurationLoader, IValidatableConfiguration
    {
        public int Number { get; set; } = 1;

        public void Validate()
        {
            if (this.Number < 1)
            {
                throw new ValidationException("Number must be at least 1.");
            }
        }
    }

    /// <summary>
    /// Represents an additional configuration used to validate cache clearing behavior.
    /// </summary>
    /// <remarks>
    /// Used alongside <see cref="SampleConfig"/> to ensure multiple types are handled correctly.
    /// </remarks>
    public sealed partial class AnotherConfig : ConfigurationLoader
    {
        /// <summary>
        /// Gets or sets a value indicating whether the configuration is enabled.
        /// </summary>
        public bool Enabled { get; set; }
    }

    [IniComment("section-comment")]
    public sealed partial class CommentedSampleConfig : ConfigurationLoader
    {
        [IniComment("number-comment")]
        public int Number { get; set; }
    }

    public sealed partial class EnumSampleConfig : ConfigurationLoader
    {
        public SampleMode Mode { get; set; }
        public SampleMode? OptionalMode { get; set; }
    }

    public sealed partial class FractionSampleConfig : ConfigurationLoader
    {
        public double Ratio { get; set; } = 0.5;
        public decimal Fee { get; set; } = 0.5m;
    }

    public enum SampleMode
    {
        Basic = 0,
        Advanced = 1,
        Legacy = 2
    }

    /// <summary>
    /// Throws from the <c>directory-created</c> event of one directory, which is raised inside the
    /// <c>try</c> that creates it.
    /// </summary>
    private sealed class ThrowingDirectoryObserver(string directory, Exception exception) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog log && log.Message.Contains(directory, StringComparison.Ordinal))
            {
                throw exception;
            }
        }
    }
}
