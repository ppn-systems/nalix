// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.IO;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Configuration;
using Nalix.Environment.Configuration.Binding;
using Nalix.Environment.IO;
using Xunit;

namespace Nalix.Environment.Tests.Configuration;

/// <summary>
/// Provides comprehensive unit tests for the public API surface of <see cref="ConfigurationManager"/>.
/// </summary>
/// <remarks>
/// This test suite validates the following behaviors:
/// <list type="bullet">
/// <item><description>Configuration loading and binding from file.</description></item>
/// <item><description>Instance caching and reuse semantics.</description></item>
/// <item><description>File path validation and safety constraints.</description></item>
/// <item><description>Reload behavior (manual and automatic).</description></item>
/// <item><description>Cache invalidation (remove/clear).</description></item>
/// <item><description>Graceful handling of missing or invalid configuration files.</description></item>
/// </list>
///
/// Each test uses an isolated temporary directory to avoid cross-test interference.
/// </remarks>
public sealed partial class ConfigurationManagerTests : IDisposable
{
    private readonly string _testDirectory;
    private readonly List<ConfigurationManager> _managers = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="ConfigurationManagerTests"/> class.
    /// </summary>
    public ConfigurationManagerTests()
    {
        _testDirectory = Path.Combine(
            Directories.ConfigurationDirectory,
            "ConfigurationManagerTests",
            Guid.NewGuid().ToString("N"));

        _ = Directory.CreateDirectory(_testDirectory);
    }

    /// <summary>
    /// Releases all <see cref="ConfigurationManager"/> instances created during the test
    /// and attempts to clean up the temporary directory.
    /// </summary>
    /// <remarks>
    /// Cleanup is best-effort and may silently ignore exceptions,
    /// especially due to asynchronous file watcher disposal.
    /// </remarks>
    public void Dispose()
    {
        foreach (ConfigurationManager manager in _managers)
        {
            try
            {
                manager.Dispose();
            }
            catch
            {
                // Test cleanup should be best-effort.
            }
        }

        try
        {
            if (Directory.Exists(_testDirectory))
            {
                Directory.Delete(_testDirectory, recursive: true);
            }
        }
        catch
        {
            // FileSystemWatcher cleanup can be asynchronous on some platforms.
        }
    }

    /// <summary>
    /// Verifies that calling <see cref="ConfigurationManager.Get{T}"/> multiple times
    /// returns the same cached instance.
    /// </summary>
    /// <remarks>
    /// This ensures that configuration objects are singleton per type within a manager instance,
    /// and no redundant allocations or rebindings occur.
    /// </remarks>
    [Fact]
    public void Get_WhenFileContainsValues_ReturnsInitializedConfiguration()
    {
        string filePath = this.WriteConfigFile(
            "appsettings.ini",
            """
            [Sample]
            Number = 42
            Message = hello
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        SampleConfig configuration = manager.Get<SampleConfig>();

        Assert.True(configuration.IsInitialized);
        Assert.Equal(42, configuration.Number);
        Assert.Equal("hello", configuration.Message);
        Assert.True(manager.IsLoaded<SampleConfig>());
        Assert.True(manager.ConfigFileExists);
    }

    /// <summary>
    /// Verifies that calling <see cref="ConfigurationManager.Get{T}"/> multiple times
    /// returns the same cached instance.
    /// </summary>
    /// <remarks>
    /// This ensures that configuration objects are singleton per type within a manager instance,
    /// and no redundant allocations or rebindings occur.
    /// </remarks>
    [Fact]
    public void Get_WhenCalledRepeatedly_ReturnsSameCachedInstance()
    {
        string filePath = this.WriteConfigFile(
            "cached.ini",
            """
            [Sample]
            Number = 7
            Message = cache
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        SampleConfig first = manager.Get<SampleConfig>();
        SampleConfig second = manager.Get<SampleConfig>();

        Assert.Same(first, second);
    }

    [Fact]
    public void Get_WhenFileDoesNotExist_ReturnsDefaultValues()
    {
        string filePath = Path.Combine(_testDirectory, "missing.ini");

        using ConfigurationManager manager = this.CreateManager(filePath);

        Assert.False(manager.ConfigFileExists);

        SampleConfig configuration = manager.Get<SampleConfig>();

        Assert.NotNull(configuration);
        Assert.True(configuration.IsInitialized);
        Assert.Equal(0, configuration.Number);
        Assert.Equal(string.Empty, configuration.Message);
        Assert.True(manager.IsLoaded<SampleConfig>());
    }

    [Fact]
    public void Get_WithPathOverload_UsesProvidedConfigurationFile()
    {
        string filePath = this.WriteConfigFile(
            "overload.ini",
            """
            [Sample]
            Number = 15
            Message = overload
            """);

        using ConfigurationManager manager = this.CreateManager();

        SampleConfig configuration = manager.Get<SampleConfig>(filePath);

        Assert.Equal(Path.GetFullPath(filePath), manager.ConfigFilePath);
        Assert.Equal(15, configuration.Number);
        Assert.Equal("overload", configuration.Message);
    }

    [Fact]
    public void ReloadAll_WhenReloadGateHeldBriefly_WaitsInsteadOfThrowingTimeoutImmediately()
    {
        string filePath = this.WriteConfigFile(
            "reload-wait.ini",
            """
            [Sample]
            Number = 10
            Message = initial
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        _ = manager.Get<SampleConfig>();

        global::System.Reflection.FieldInfo gateField = typeof(ConfigurationManager).GetField(
            "_reloadGate",
            global::System.Reflection.BindingFlags.NonPublic | global::System.Reflection.BindingFlags.Instance)!;
        global::System.Threading.SemaphoreSlim gate = (global::System.Threading.SemaphoreSlim)gateField.GetValue(manager)!;
        gate.Wait();

        global::System.Threading.Tasks.Task releaser = global::System.Threading.Tasks.Task.Run(async () =>
        {
            await global::System.Threading.Tasks.Task.Delay(120);
            _ = gate.Release();
        });

        Exception? ex = Record.Exception(() => manager.ReloadAll());
        releaser.GetAwaiter().GetResult();

        Assert.Null(ex);
    }

    [Fact]
    public async global::System.Threading.Tasks.Task FileWatcher_WhenConfigAtomicallyReplacedViaMove_ReloadsConfiguration()
    {
        string filePath = this.WriteConfigFile(
            "atomic-watch.ini",
            """
            [Sample]
            Number = 1
            Message = v1
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        SampleConfig cfg = manager.Get<SampleConfig>();
        Assert.Equal(1, cfg.Number);

        string tempPath = Path.Combine(_testDirectory, "atomic-watch.ini.tmp");
        File.WriteAllText(
            tempPath,
            """
            [Sample]
            Number = 42
            Message = v2
            """.ReplaceLineEndings(System.Environment.NewLine));

        File.Move(tempPath, filePath, overwrite: true);

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (cfg.Number != 42 && DateTime.UtcNow < deadline)
        {
            await global::System.Threading.Tasks.Task.Delay(50);
        }

        Assert.Equal(42, cfg.Number);
        Assert.Equal("v2", cfg.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SetConfigFilePath_WhenPathIsNullOrWhitespace_ThrowsArgumentException(string? path)
    {
        using ConfigurationManager manager = this.CreateManager();

        _ = Assert.Throws<ArgumentException>(() => manager.SetConfigFilePath(path!));
    }

    [Fact]
    public void SetConfigFilePath_WhenPathIsOutsideConfigurationDirectory_ThrowsInternalErrorException()
    {
        using ConfigurationManager manager = this.CreateManager();
        string outsidePath = Path.Combine(Path.GetTempPath(), $"outside_{Guid.NewGuid():N}.ini");

        _ = Assert.Throws<InternalErrorException>(() => manager.SetConfigFilePath(outsidePath));
    }

    [Fact]
    public void SetConfigFilePath_WhenSwitchingFiles_PreservesCachedState()
    {
        string firstPath = this.WriteConfigFile(
            "first.ini",
            """
            [Sample]
            Number = 1
            """);

        string secondPath = this.WriteConfigFile(
            "second.ini",
            """
            [Sample]
            Number = 2
            """);

        using ConfigurationManager manager = this.CreateManager(firstPath);
        SampleConfig config1 = manager.Get<SampleConfig>();
        Assert.Equal(1, config1.Number);

        manager.SetConfigFilePath(secondPath);
        SampleConfig config2 = manager.Get<SampleConfig>();
        Assert.Equal(2, config2.Number);
        Assert.NotSame(config1, config2);

        // Switch back to first - should be instantaneous (L1 Cache hit)
        manager.SetConfigFilePath(firstPath);
        SampleConfig config1_again = manager.Get<SampleConfig>();
        Assert.Same(config1, config1_again);
        Assert.Equal(1, config1_again.Number);
    }

    [Fact]
    public void SetConfigFilePath_WhenPathIsAlreadyActive_KeepsCurrentFile()
    {
        string filePath = this.WriteConfigFile(
            "same-path.ini",
            """
            [Sample]
            Number = 7
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        SampleConfig before = manager.Get<SampleConfig>();

        manager.SetConfigFilePath(filePath);

        Assert.Equal(Path.GetFullPath(filePath), manager.ConfigFilePath);
        Assert.Same(before, manager.Get<SampleConfig>());
    }

    [Fact]
    public void SetConfigFilePath_WhenPathDiffersOnlyByCaseOnCaseSensitiveFileSystem_SwitchesFile()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux file names are case-sensitive; Windows and macOS default to case-insensitive.");

        string lowerPath = this.WriteConfigFile(
            "case-test.ini",
            """
            [Sample]
            Number = 1
            """);

        string upperPath = this.WriteConfigFile(
            "Case-Test.ini",
            """
            [Sample]
            Number = 2
            """);

        using ConfigurationManager manager = this.CreateManager(lowerPath);
        Assert.Equal(1, manager.Get<SampleConfig>().Number);

        manager.SetConfigFilePath(upperPath);

        Assert.Equal(Path.GetFullPath(upperPath), manager.ConfigFilePath);
        Assert.Equal(2, manager.Get<SampleConfig>().Number);
    }

    [Fact]
    public void Get_WithPathCalledTwice_ReturnsSameContainer()
    {
        string filePath = this.WriteConfigFile(
            "get-same-path.ini",
            """
            [Sample]
            Number = 8
            """);

        using ConfigurationManager manager = this.CreateManager();

        SampleConfig first = manager.Get<SampleConfig>(filePath);
        SampleConfig second = manager.Get<SampleConfig>(filePath);

        Assert.Same(first, second);
        Assert.Equal(8, second.Number);
    }

    [Fact]
    public void SetConfigFilePath_WhenSwitchingBackToFileEditedMeanwhile_ReadsNewValues()
    {
        string firstPath = this.WriteConfigFile(
            "edited-first.ini",
            """
            [Sample]
            Number = 1
            """);

        string secondPath = this.WriteConfigFile(
            "edited-second.ini",
            """
            [Sample]
            Number = 2
            """);

        using ConfigurationManager manager = this.CreateManager(firstPath);
        Assert.Equal(1, manager.Get<SampleConfig>().Number);

        manager.SetConfigFilePath(secondPath);
        Assert.Equal(2, manager.Get<SampleConfig>().Number);

        // Edit the first file while it is not the active (watched) one.
        _ = this.WriteConfigFile(
            "edited-first.ini",
            """
            [Sample]
            Number = 3
            """);

        manager.SetConfigFilePath(firstPath);

        Assert.Equal(3, manager.Get<SampleConfig>().Number);
    }

    [Fact]
    public void SetConfigFilePath_WhenAutoReloadIsEnabled_UpdatesContextTimestamp()
    {
        string firstPath = this.WriteConfigFile(
            "auto-first.ini",
            """
            [Sample]
            Number = 10
            """);

        string secondPath = this.WriteConfigFile(
            "auto-second.ini",
            """
            [Sample]
            Number = 20
            """);

        using ConfigurationManager manager = this.CreateManager(firstPath);
        _ = manager.Get<SampleConfig>();

        DateTime beforeReload = manager.LastReloadTime;
        manager.SetConfigFilePath(secondPath, autoReload: true);

        Assert.Equal(Path.GetFullPath(secondPath), manager.ConfigFilePath);
        Assert.True(manager.LastReloadTime >= beforeReload);
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationManager.ReloadAll"/> reloads configuration data
    /// when the underlying file content changes.
    /// </summary>
    /// <remarks>
    /// This test ensures:
    /// <list type="bullet">
    /// <item><description>Existing instances are updated in-place (no new allocation).</description></item>
    /// <item><description>New values are correctly rebound from disk.</description></item>
    /// <item><description><see cref="ConfigurationManager.LastReloadTime"/> is updated.</description></item>
    /// </list>
    /// </remarks>
    [Fact]
    public void ReloadAll_WhenFileChanges_ReloadsConfigurationsAndUpdatesTimestamp()
    {
        string filePath = this.WriteConfigFile(
            "reload.ini",
            """
            [Sample]
            Number = 5
            Message = initial
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        SampleConfig configuration = manager.Get<SampleConfig>();
        DateTime beforeReload = manager.LastReloadTime;

        System.Threading.Thread.Sleep(20);

        File.WriteAllText(
            filePath,
            """
            [Sample]
            Number = 99
            Message = updated
            """);

        manager.ReloadAll();

        Assert.Equal(99, configuration.Number);
        Assert.Equal("updated", configuration.Message);
        Assert.True(manager.LastReloadTime > beforeReload);
    }

    [Fact]
    public void ReloadAll_WhenKeyIsRemoved_RestoresTheDeclaredDefaultAndWritesIt()
    {
        string filePath = this.WriteConfigFile(
            "reload-removed-key.ini",
            """
            [DefaultedSample]
            Limit = 50
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        DefaultedSampleConfig configuration = manager.Get<DefaultedSampleConfig>();
        Assert.Equal(50, configuration.Limit);

        // The operator deletes the override to go back to the default.
        File.WriteAllText(filePath, "[DefaultedSample]".ReplaceLineEndings(System.Environment.NewLine) + System.Environment.NewLine);
        manager.ReloadAll();
        manager.Flush();

        Assert.Equal(25, configuration.Limit);
        string written = File.ReadAllText(filePath);
        Assert.DoesNotContain("50", written, StringComparison.Ordinal);
        Assert.Contains("25", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Get_WhenDateKeyIsMissing_WritesDefaultThatReadsBackUnchanged()
    {
        string filePath = this.WriteConfigFile("dated-default.ini", "[DatedSample]");
        System.DateTime expected = new(2024, 1, 2, 3, 4, 5, 678, System.DateTimeKind.Utc);

        using (ConfigurationManager first = this.CreateManager(filePath))
        {
            Assert.Equal(expected, first.Get<DatedSampleConfig>().Since);
            first.Flush();
        }

        // A fresh load reads the default that the first load wrote for the missing key.
        using ConfigurationManager second = this.CreateManager(filePath);
        DatedSampleConfig reloaded = second.Get<DatedSampleConfig>();

        Assert.Equal(expected, reloaded.Since);
        Assert.Equal(System.DateTimeKind.Utc, reloaded.Since.Kind);
    }

    [Fact]
    public void Get_AfterInvalidFileIsFixed_ReturnsConfigurationInsteadOfTheEarlierFailure()
    {
        string filePath = this.WriteConfigFile(
            "invalid-then-fixed.ini",
            """
            [ValidatedSample]
            Number = 0
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        _ = Assert.Throws<ValidationException>(() => manager.Get<ValidatedSampleConfig>());

        File.WriteAllText(
            filePath,
            """
            [ValidatedSample]
            Number = 8
            """.ReplaceLineEndings(System.Environment.NewLine));
        manager.ReloadAll();

        ValidatedSampleConfig configuration = manager.Get<ValidatedSampleConfig>();

        Assert.Equal(8, configuration.Number);
        Assert.True(manager.IsLoaded<ValidatedSampleConfig>());
    }

    [Fact]
    public void ReloadAll_WhenNewValuesFailValidation_KeepsTheLastValidValues()
    {
        string filePath = this.WriteConfigFile(
            "reload-invalid.ini",
            """
            [ValidatedSample]
            Number = 8
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        ValidatedSampleConfig configuration = manager.Get<ValidatedSampleConfig>();
        Assert.Equal(8, configuration.Number);

        File.WriteAllText(
            filePath,
            """
            [ValidatedSample]
            Number = 0
            """.ReplaceLineEndings(System.Environment.NewLine));
        manager.ReloadAll();

        // The reload is reported as failed; the instance callers already hold must not carry the rejected value.
        Assert.Equal(8, configuration.Number);
    }

    [Fact]
    public void Get_WhenInitializationFails_DoesNotReportTheTypeAsLoaded()
    {
        string filePath = this.WriteConfigFile(
            "invalid.ini",
            """
            [ValidatedSample]
            Number = 0
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        _ = Assert.Throws<ValidationException>(() => manager.Get<ValidatedSampleConfig>());

        Assert.False(manager.IsLoaded<ValidatedSampleConfig>());
    }

    [Fact]
    public void Remove_WhenConfigurationWasLoaded_RemovesItFromCache()
    {
        string filePath = this.WriteConfigFile(
            "remove.ini",
            """
            [Sample]
            Number = 8
            Message = remove
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        SampleConfig first = manager.Get<SampleConfig>();

        bool removed = manager.Remove<SampleConfig>();
        SampleConfig second = manager.Get<SampleConfig>();

        Assert.True(removed);
        Assert.NotSame(first, second);
        Assert.True(manager.IsLoaded<SampleConfig>());
    }

    [Fact]
    public void Remove_WhenConfigurationWasNotLoaded_ReturnsFalse()
    {
        using ConfigurationManager manager = this.CreateManager();

        bool removed = manager.Remove<SampleConfig>();

        Assert.False(removed);
    }

    [Fact]
    public void ClearAll_WhenConfigurationsWereLoaded_RemovesAllCachedInstances()
    {
        string filePath = this.WriteConfigFile(
            "clear.ini",
            """
            [Sample]
            Number = 3
            Message = clear
            [Another]
            Enabled = true
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        SampleConfig sample = manager.Get<SampleConfig>();
        AnotherConfig another = manager.Get<AnotherConfig>();

        manager.ClearAll();

        Assert.False(manager.IsLoaded<SampleConfig>());
        Assert.False(manager.IsLoaded<AnotherConfig>());

        SampleConfig reloadedSample = manager.Get<SampleConfig>();
        AnotherConfig reloadedAnother = manager.Get<AnotherConfig>();

        Assert.NotSame(sample, reloadedSample);
        Assert.NotSame(another, reloadedAnother);
    }

    [Fact]
    public void Flush_WhenConfigurationNotCreated_DoesNotThrow()
    {
        string filePath = Path.Combine(_testDirectory, "flush.ini");

        using ConfigurationManager manager = this.CreateManager(filePath);

        Exception? exception = Record.Exception(manager.Flush);

        Assert.Null(exception);
    }

    [Fact]
    public void Flush_WhenInitializationAddsMissingComments_PersistsCommentsToFile()
    {
        string filePath = this.WriteConfigFile(
            "flush-comments.ini",
            """
            [CommentedSample]
            Number = 9
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        _ = manager.Get<CommentedSampleConfig>();

        manager.Flush();

        string content = File.ReadAllText(filePath);
        Assert.Contains("; section-comment", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Flush_WhenSectionExistsWithoutComment_AddsSectionComment()
    {
        string filePath = this.WriteConfigFile(
            "flush-section-comment.ini",
            """
            [CommentedSample]
            Number = 1
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        _ = manager.Get<CommentedSampleConfig>();
        manager.Flush();

        string content = File.ReadAllText(filePath);
        Assert.Contains("; section-comment", content, StringComparison.Ordinal);
        Assert.Contains("Number", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Clone_WhenConfigurationInitialized_CopiesValuesAndMetadata()
    {
        string filePath = this.WriteConfigFile(
            "clone.ini",
            """
            [Sample]
            Number = 73
            Message = cloned
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);
        SampleConfig original = manager.Get<SampleConfig>();

        SampleConfig clone = original.Clone<SampleConfig>();

        Assert.NotSame(original, clone);
        Assert.True(clone.IsInitialized);
        Assert.Equal(original.Number, clone.Number);
        Assert.Equal(original.Message, clone.Message);
        Assert.Equal(original.LastInitializationTime, clone.LastInitializationTime);
    }

    [Fact]
    public void Get_WhenFileContainsEnumValues_BindsEnumAndNullableEnum()
    {
        string filePath = this.WriteConfigFile(
            "enum.ini",
            """
            [EnumSample]
            Mode = Advanced
            OptionalMode = 2
            """);

        using ConfigurationManager manager = this.CreateManager(filePath);

        EnumSampleConfig configuration = manager.Get<EnumSampleConfig>();

        Assert.Equal(SampleMode.Advanced, configuration.Mode);
        Assert.Equal(SampleMode.Legacy, configuration.OptionalMode);
    }

    [Fact]
    public void Get_WhenDefaultsWrittenUnderCommaDecimalCulture_ReadsThemBackUnchanged()
    {
        string filePath = Path.Combine(_testDirectory, "culture-defaults.ini");
        global::System.Globalization.CultureInfo previous = global::System.Globalization.CultureInfo.CurrentCulture;

        try
        {
            // de-DE writes 0.5 as "0,5"; the INI readers parse numbers with the invariant culture.
            global::System.Globalization.CultureInfo.CurrentCulture = new global::System.Globalization.CultureInfo("de-DE");

            using (ConfigurationManager writer = this.CreateManager(filePath))
            {
                _ = writer.Get<FractionSampleConfig>();
                writer.Flush();
            }

            string content = File.ReadAllText(filePath);
            Assert.DoesNotContain("0,5", content, StringComparison.Ordinal);

            using ConfigurationManager reader = this.CreateManager(filePath);
            FractionSampleConfig configuration = reader.Get<FractionSampleConfig>();

            Assert.Equal(0.5, configuration.Ratio);
            Assert.Equal(0.5m, configuration.Fee);
        }
        finally
        {
            global::System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Get_WhenNegativeValueReadUnderCultureWithMarkedMinusSign_KeepsValueFromFile()
    {
        string filePath = this.WriteConfigFile(
            "culture-negative.ini",
            """
            [Sample]
            Number = -5
            Message = hello
            """);
        global::System.Globalization.CultureInfo previous = global::System.Globalization.CultureInfo.CurrentCulture;

        try
        {
            // he-IL's minus sign is U+200E followed by '-', so a current-culture parse rejects a plain "-5".
            global::System.Globalization.CultureInfo.CurrentCulture = new global::System.Globalization.CultureInfo("he-IL");

            using ConfigurationManager manager = this.CreateManager(filePath);
            SampleConfig configuration = manager.Get<SampleConfig>();
            manager.Flush();

            Assert.Equal(-5, configuration.Number);
            Assert.Matches(@"(?m)^Number\s*=\s*-5\s*$", File.ReadAllText(filePath));
        }
        finally
        {
            global::System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    private ConfigurationManager CreateManager(string? filePath = null)
    {
        ConfigurationManager manager = new();
        _managers.Add(manager);

        if (filePath is not null)
        {
            manager.SetConfigFilePath(filePath, autoReload: true);
        }

        return manager;
    }

    private string WriteConfigFile(string fileName, string content)
    {
        string filePath = Path.Combine(_testDirectory, fileName);
        File.WriteAllText(filePath, content.ReplaceLineEndings(System.Environment.NewLine));
        return filePath;
    }

    [Fact]
    public void Get_WhenCreatingTheDirectoryFailsFatally_LetsTheExceptionThrough()
    {
        OutOfMemoryException fatal = new("simulated");

        Exception? thrown = this.GetWithFailingDirectoryCreation(fatal);

        Assert.Same(fatal, thrown);
    }

    [Fact]
    public void Get_WhenCreatingTheDirectoryFailsNonFatally_WrapsInInvalidOperationException()
    {
        NotSupportedException failure = new("simulated");

        Exception? thrown = this.GetWithFailingDirectoryCreation(failure);

        InvalidOperationException wrapper = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Same(failure, wrapper.InnerException);
    }

    private Exception? GetWithFailingDirectoryCreation(Exception exception)
    {
        string directory = Path.Combine(_testDirectory, "missing");
        ConfigurationManager manager = new();
        _managers.Add(manager);
        // The file watcher needs the directory; removing it afterwards makes the manager create it again.
        _ = Directory.CreateDirectory(directory);
        manager.SetConfigFilePath(Path.Combine(directory, "app.ini"), autoReload: false);
        Directory.Delete(directory);

        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new ThrowingDirectoryObserver(directory, exception));

        return Record.Exception(() => manager.Get<DefaultedSampleConfig>());
    }
}
