// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Validation;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Hosting.Options;

/// <summary>
/// Provides configuration options for Nalix hosting and bootstrapping.
/// </summary>
[IniComment("Hosting configuration — controls startup diagnostics, console behavior, and lifecycle settings")]
public sealed partial class HostingOptions : ConfigurationLoader, IValidatableConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether to disable clearing the console on startup.
    /// </summary>
    [IniComment("If true, the console will not be cleared during the startup sequence")]
    public bool DisableConsoleClear { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether to disable the startup banner.
    /// </summary>
    [IniComment("If true, the Nalix startup banner and diagnostic info will not be printed")]
    public bool DisableStartupBanner { get; set; } = false;

    /// <summary>
    /// Gets or sets the minimum number of worker threads in the ThreadPool.
    /// </summary>
    [IniComment("Minimum worker threads for the ThreadPool (0 = system default, recommended: processor count * 2)")]
    [ValueRange(0, int.MaxValue)]
    public int MinWorkerThreads { get; set; } = 0;

    /// <summary>
    /// Gets or sets the minimum number of completion port threads in the ThreadPool.
    /// </summary>
    [IniComment("Minimum completion port threads for the ThreadPool (0 = system default)")]
    [ValueRange(0, int.MaxValue)]
    public int MinCompletionPortThreads { get; set; } = 0;

    /// <summary>
    /// Gets or sets a value indicating whether to enable global unhandled exception handling and logging.
    /// </summary>
    [IniComment("If true, global unhandled exceptions will be caught and logged before process exit")]
    public bool EnableGlobalExceptionHandling { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether to enable high-precision timers on Windows.
    /// </summary>
    [IniComment("If true, timeBeginPeriod(1) will be called on Windows to improve timer resolution (recommended for low-latency)")]
    public bool EnableHighPrecisionTimer { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum time in milliseconds to drain in-flight packets on active connections during shutdown (<c>0</c> = skip drain, default <c>2000</c>).
    /// </summary>
    [IniComment("Maximum time in milliseconds to drain in-flight packets on active connections during shutdown (0 = skip drain, default 2000)")]
    [ValueRange(0, 300_000)]
    public int GracefulDrainTimeoutMs { get; set; } = 2000;

    /// <summary>
    /// Gets or sets the maximum time in milliseconds to wait for background worker groups to stop during shutdown (<c>0</c> = infinite, default <c>10000</c>).
    /// </summary>
    [IniComment("Maximum time in milliseconds to wait for background worker groups to stop during shutdown (0 = infinite, default 10000)")]
    [ValueRange(0, 300_000)]
    public int ShutdownTimeoutMs { get; set; } = 10_000;

    /// <summary>
    /// Validates the configuration options.
    /// </summary>
    public void Validate() => this.ValidateDataAnnotations();
}
