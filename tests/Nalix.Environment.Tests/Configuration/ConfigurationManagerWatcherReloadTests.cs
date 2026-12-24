// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Configuration;
using Nalix.Environment.Configuration.Binding;
using Nalix.Environment.IO;
using Xunit;
using static Nalix.Environment.Tests.Configuration.ConfigurationManagerTests;

namespace Nalix.Environment.Tests.Configuration;

/// <summary>
/// Verifies which containers the file watcher of <see cref="ConfigurationManager"/> re-binds.
/// </summary>
public sealed partial class ConfigurationManagerWatcherReloadTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private readonly string _testDirectory;
    private readonly ConfigurationManager _manager = new();

    public ConfigurationManagerWatcherReloadTests()
    {
        _testDirectory = Path.Combine(
            Directories.ConfigurationDirectory, nameof(ConfigurationManagerWatcherReloadTests), Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(_testDirectory);
    }

    private string FilePath => Path.Combine(_testDirectory, "watched.ini");

    public void Dispose()
    {
        _manager.Dispose();

        try
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
        catch (IOException)
        {
            // FileSystemWatcher cleanup can be asynchronous on some platforms.
        }
    }

    [Fact]
    public void FileWatcher_WhenOwnFlushCreatesTheFile_KeepsValuesSetInCode()
    {
        _manager.SetConfigFilePath(this.FilePath);
        SampleConfig sample = _manager.Get<SampleConfig>();
        sample.Number = 77;

        this.AwaitWatcher(_manager.Flush);

        Assert.Equal(77, sample.Number);
    }

    [Fact]
    public void FileWatcher_WhenOneSectionIsEdited_RebindsOnlyThatSection()
    {
        (SampleConfig sample, AnotherConfig another) = this.BindTwoSections();
        another.Enabled = true;

        this.AwaitWatcher(() => this.Edit("Number", "5"));

        Assert.Equal(5, sample.Number);
        Assert.True(another.Enabled);
    }

    [Fact]
    public void FileWatcher_WhenEditedSectionWasSetInCode_FileWinsAndRaisesManualOverrideOverwritten()
    {
        using OverwrittenObserver observer = new();
        (SampleConfig sample, AnotherConfig another) = this.BindTwoSections();
        sample.Number = 77;
        another.Enabled = true;
        _manager.MarkManuallyConfigured<SampleConfig>();
        _manager.MarkManuallyConfigured<AnotherConfig>();

        this.AwaitWatcher(() => this.Edit("Number", "5"));

        Assert.Equal(5, sample.Number);
        Assert.Contains(observer.Messages, m => m.EndsWith($"type={nameof(SampleConfig)}", StringComparison.Ordinal));
        Assert.DoesNotContain(observer.Messages, m => m.EndsWith($"type={nameof(AnotherConfig)}", StringComparison.Ordinal));
    }

    [Fact]
    public void FileWatcher_WhenFileIsReplacedByRename_RebindsTheChangedSection()
    {
        (SampleConfig sample, AnotherConfig another) = this.BindTwoSections();
        sample.Number = 77;
        another.Enabled = true;
        string replacement = this.FilePath + ".new";
        File.WriteAllText(replacement, "[Sample]\nNumber = 9\nMessage = renamed\n\n[Another]\nEnabled = False\n");

        this.AwaitWatcher(() => File.Move(replacement, this.FilePath, overwrite: true));

        Assert.Equal(9, sample.Number);
        Assert.True(another.Enabled);
    }

    [Fact]
    public void FileWatcher_WhenValueIsUpdatedAndFlushed_ReachesTheBoundObject()
    {
        (SampleConfig sample, AnotherConfig another) = this.BindTwoSections();
        another.Enabled = true;

        this.AwaitWatcher(() =>
        {
            _manager.UpdateValue<SampleConfig>(nameof(SampleConfig.Number), 31);
            _manager.Flush();
        });

        Assert.Equal(31, sample.Number);
        Assert.True(another.Enabled);
    }

    [Fact]
    public void FileWatcher_WhenKeyIsRemoved_RestoresTheDeclaredDefault()
    {
        _manager.SetConfigFilePath(this.FilePath);
        DefaultedSampleConfig defaulted = _manager.Get<DefaultedSampleConfig>();
        this.AwaitWatcher(_manager.Flush);
        defaulted.Limit = 90;

        this.AwaitWatcher(() => File.WriteAllText(this.FilePath, "[DefaultedSample]\n"));

        Assert.Equal(25, defaulted.Limit);
    }

    [Fact]
    public void FileWatcher_WhenEditArrivesBeforeTheTemplateWasFlushed_KeepsTheUnflushedSection()
    {
        File.WriteAllText(this.FilePath, "[Sample]\nNumber = 1\nMessage = a\n");
        _manager.SetConfigFilePath(this.FilePath);
        SampleConfig sample = _manager.Get<SampleConfig>();
        AnotherConfig another = _manager.Get<AnotherConfig>();
        another.Enabled = true;

        this.AwaitWatcher(() => this.Edit("Number", "5"));
        _manager.Flush();

        Assert.Equal(5, sample.Number);
        Assert.True(another.Enabled);
        Assert.Contains("[Another]", File.ReadAllText(this.FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void FileWatcher_WhenEditWasAlreadyReadFromDisk_StillRebinds()
    {
        (SampleConfig sample, _) = this.BindTwoSections();

        this.AwaitWatcher(() =>
        {
            this.Edit("Number", "5");

            // Makes the INI data re-read the file on its own, ahead of the watcher.
            _manager.UpdateValue<AnotherConfig>(nameof(AnotherConfig.Enabled), false);
        });

        Assert.Equal(5, sample.Number);
    }

    [Fact]
    public void ReloadAll_WhenNoSectionChanged_RebindsEveryContainer()
    {
        (SampleConfig sample, AnotherConfig another) = this.BindTwoSections();
        sample.Number = 77;
        another.Enabled = true;

        _manager.ReloadAll();

        Assert.Equal(1, sample.Number);
        Assert.False(another.Enabled);
    }

    [Fact]
    public void FileWatcher_WhenLaterContainerAddsKeysToSharedSection_KeepsValuesSetInCode()
    {
        _manager.SetConfigFilePath(this.FilePath);
        SharedConfig first = _manager.Get<SharedConfig>();
        _ = _manager.Get<SharedOptions>();
        first.First = 77;

        this.AwaitWatcher(_manager.Flush);

        Assert.Equal(77, first.First);
    }

    [Fact]
    public async Task FileWatcher_WhenFirstBindingsOfSharedSectionOverlap_KeepsValuesSetInCode()
    {
        _manager.SetConfigFilePath(this.FilePath);
        using Barrier bothStarted = new(2);
        RacingConfig.OnBinding = RacingOptions.OnBinding = () => Assert.True(bothStarted.SignalAndWait(s_timeout));
        Task<RacingConfig> config = Task.Factory.StartNew(_manager.Get<RacingConfig>, TaskCreationOptions.LongRunning);
        Task<RacingOptions> options = Task.Factory.StartNew(_manager.Get<RacingOptions>, TaskCreationOptions.LongRunning);
        RacingConfig first = await config.WaitAsync(s_timeout);
        RacingOptions second = await options.WaitAsync(s_timeout);
        RacingConfig.OnBinding = RacingOptions.OnBinding = null;
        first.First = 77;
        second.Second = 88;

        this.AwaitWatcher(_manager.Flush);

        Assert.Equal(77, first.First);
        Assert.Equal(88, second.Second);
    }

    [Fact]
    public void FileWatcher_WhenSharingContainerFailsValidation_KeepsValuesSetInCode()
    {
        _manager.SetConfigFilePath(this.FilePath);
        RejectedConfig accepted = _manager.Get<RejectedConfig>();
        _ = Assert.Throws<ValidationException>(_manager.Get<RejectedOptions>);
        accepted.First = 77;

        this.AwaitWatcher(_manager.Flush);

        Assert.Equal(77, accepted.First);
    }

    [Fact]
    public void FileWatcher_WhenBindingGetsSharingContainer_KeepsValuesSetInCode()
    {
        _manager.SetConfigFilePath(this.FilePath);
        NestedOptions? inner = null;
        NestedConfig.OnBinding = () => inner = _manager.Get<NestedOptions>();
        NestedConfig outer = _manager.Get<NestedConfig>();
        NestedConfig.OnBinding = null;
        outer.First = 77;
        inner!.Second = 88;

        this.AwaitWatcher(_manager.Flush);

        Assert.Equal(77, outer.First);
        Assert.Equal(88, inner.Second);
    }

    [Theory]
    [InlineData("First")]
    [InlineData("Second")]
    public void FileWatcher_WhenKeyIsRemovedFromSharedSection_RebindsEveryContainerOfTheSection(string removed)
    {
        File.WriteAllText(this.FilePath, "[Shared]\nFirst = 1\nSecond = 2\n");
        _manager.SetConfigFilePath(this.FilePath);
        SharedConfig first = _manager.Get<SharedConfig>();
        SharedOptions second = _manager.Get<SharedOptions>();
        first.First = 77;
        second.Second = 88;
        string kept = removed == "First" ? "Second = 2" : "First = 1";

        this.AwaitWatcher(() => File.WriteAllText(this.FilePath, $"[Shared]\n{kept}\n"));

        Assert.Equal(1, first.First);
        Assert.Equal(2, second.Second);
    }

    [Fact]
    public void FileWatcher_WhenKeyAddedByAnotherProcessIsRemoved_RestoresTheDeclaredDefault()
    {
        _manager.SetConfigFilePath(this.FilePath);
        DefaultedSampleConfig defaulted = _manager.Get<DefaultedSampleConfig>();
        this.AwaitWatcher(() => File.WriteAllText(this.FilePath, "[DefaultedSample]\nLimit = 25\n"));
        defaulted.Limit = 77;

        this.AwaitWatcher(() => File.WriteAllText(this.FilePath, "[DefaultedSample]\n"));

        Assert.Equal(25, defaulted.Limit);
    }

    [Fact]
    public void FileWatcher_WhenValueIsEditedToTheTemplateValue_Rebinds()
    {
        _manager.SetConfigFilePath(this.FilePath);
        DefaultedSampleConfig defaulted = _manager.Get<DefaultedSampleConfig>();
        this.AwaitWatcher(() => File.WriteAllText(this.FilePath, "[DefaultedSample]\nLimit = 9\n"));
        _ = _manager.Remove<DefaultedSampleConfig>();
        defaulted = _manager.Get<DefaultedSampleConfig>();

        this.AwaitWatcher(() => File.WriteAllText(this.FilePath, "[DefaultedSample]\nLimit = 25\n"));

        Assert.Equal(25, defaulted.Limit);
    }

    private (SampleConfig Sample, AnotherConfig Another) BindTwoSections()
    {
        File.WriteAllText(this.FilePath, "[Sample]\nNumber = 1\nMessage = a\n\n[Another]\nEnabled = False\n");
        _manager.SetConfigFilePath(this.FilePath);
        return (_manager.Get<SampleConfig>(), _manager.Get<AnotherConfig>());
    }

    private void Edit(string key, string value)
    {
        string[] lines = File.ReadAllLines(this.FilePath);
        int index = Array.FindIndex(lines, l => l.StartsWith(key, StringComparison.Ordinal));
        lines[index] = $"{key} = {value}";
        File.WriteAllLines(this.FilePath, lines);
    }

    /// <summary>
    /// Runs <paramref name="write"/> and waits until the watcher has handled it.
    /// </summary>
    private void AwaitWatcher(Action write)
    {
        DateTime before = _manager.LastReloadTime;

        write();

        Assert.True(
            SpinWait.SpinUntil(() => _manager.LastReloadTime > before, s_timeout),
            "The file watcher did not handle the write in time.");
    }

    public sealed partial class SharedConfig : ConfigurationLoader
    {
        public int First { get; set; } = 1;
    }

    public sealed partial class SharedOptions : ConfigurationLoader
    {
        public int Second { get; set; } = 2;
    }

    public sealed partial class RacingConfig : ConfigurationLoader
    {
        private int _first = 1;

        internal static Action? OnBinding { get; set; }

        public int First
        {
            get => _first;
            set
            {
                OnBinding?.Invoke();
                _first = value;
            }
        }
    }

    public sealed partial class RacingOptions : ConfigurationLoader
    {
        private int _second = 2;

        internal static Action? OnBinding { get; set; }

        public int Second
        {
            get => _second;
            set
            {
                OnBinding?.Invoke();
                _second = value;
            }
        }
    }

    public sealed partial class NestedConfig : ConfigurationLoader
    {
        private int _first = 1;

        internal static Action? OnBinding { get; set; }

        public int First
        {
            get => _first;
            set
            {
                OnBinding?.Invoke();
                _first = value;
            }
        }
    }

    public sealed partial class NestedOptions : ConfigurationLoader
    {
        public int Second { get; set; } = 2;
    }

    public sealed partial class RejectedConfig : ConfigurationLoader
    {
        public int First { get; set; } = 1;
    }

    public sealed partial class RejectedOptions : ConfigurationLoader, IValidatableConfiguration
    {
        public int Second { get; set; } = 2;

        public void Validate() => throw new ValidationException("Always rejected.");
    }

    private sealed class OverwrittenObserver : IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly IDisposable _subscription;

        public OverwrittenObserver() => _subscription = DiagnosticsEvents.Source.Subscribe(this);

        public ConcurrentQueue<string> Messages { get; } = new();

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == DiagnosticsEvents.Configuration.ManualOverrideOverwritten && value.Value is DiagnosticLog log)
            {
                this.Messages.Enqueue(log.Message);
            }
        }

        public void Dispose() => _subscription.Dispose();
    }
}
