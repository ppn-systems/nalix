// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Nalix.Harness.Desktop.ViewModels;

namespace Nalix.Harness.Desktop.Views.Pages;

internal sealed partial class LoadBenchmarkView : UserControl
{
    public LoadBenchmarkView() => this.InitializeComponent();

    private async void OnCopyMarkdownClicked(object? sender, RoutedEventArgs e)
    {
        if (this.DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        string markdown = vm.LoadBenchmark.BuildMarkdownReport();
        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null && !string.IsNullOrWhiteSpace(markdown))
        {
            await clipboard.SetTextAsync(markdown);
            vm.NotifyMarkdownCopied(vm.LoadBenchmark.CompletedRunsCount);
        }
    }
}
