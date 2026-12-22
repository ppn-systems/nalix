// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Configuration;
using Nalix.Environment.IO;
using Nalix.Framework.Injection;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Network.Options;

namespace Nalix.Network.Internal.Security;

/// <summary>
/// Keeps a <see cref="NetworkAccessList"/> in step with its files on disk: a file watcher reacts within a fraction
/// of a second, and a recurring poll covers the changes the watcher misses.
/// </summary>
internal sealed class AccessListReloader : IDisposable
{
    private readonly NetworkAccessList _accessList;
    private readonly string _jobName;

    private int _disposed;
    private int _reloadPending;
    private IRecurringHandle? _pollJob;
    private FileSystemWatcher? _watcher;

    // Last-write time of each list file as of the last reload; DateTime.MinValue while the file does not exist.
    private DateTime _blacklistStamp = DateTime.MinValue;
    private DateTime _proxiesStamp = DateTime.MinValue;

    /// <param name="accessList">The list to reload.</param>
    /// <param name="jobName">The name of the recurring poll, unique among the scheduled jobs.</param>
    public AccessListReloader(NetworkAccessList accessList, string jobName)
    {
        _jobName = jobName;
        _accessList = accessList;
    }

    /// <summary>Starts the recurring poll and the file watcher.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Start()
    {
        TaskManager taskManager = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();

        _pollJob = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
            name: _jobName,
            interval: TimeSpan.FromSeconds(60),
            work: _ =>
            {
                this.CheckFileChanges();
                return ValueTask.CompletedTask;
            },
            options: new RecurringOptions
            {
                NonReentrant = true,
                Tag = TaskNaming.Tags.Service,
                Jitter = TimeSpan.FromSeconds(5)
            }
        );

        try
        {
            _watcher = new FileSystemWatcher(Directories.ConfigurationDirectory)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                Filter = "*.txt",
                EnableRaisingEvents = true
            };
            _watcher.Changed += this.OnFileChanged;
            _watcher.Created += this.OnFileChanged;
            _watcher.Deleted += this.OnFileChanged;
            _watcher.Renamed += this.OnFileChanged;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog("NW.ConnectionGuard:Internal", "watcher-init-failed relying-on-polling=true", ex));
            }
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (e.Name != null && (
            e.Name.Equals(ConfigurationManager.Instance.Get<ConnectionBlacklistStoreOptions>().StoreFileName, StringComparison.OrdinalIgnoreCase) ||
            e.Name.Equals(ConfigurationManager.Instance.Get<TrustedProxyOptions>().StoreFileName, StringComparison.OrdinalIgnoreCase)))
        {
            if (Interlocked.CompareExchange(ref _reloadPending, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300).ConfigureAwait(false);
                    try
                    {
                        this.CheckFileChanges();
                    }
                    catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted, new DiagnosticLog("NW.ConnectionGuard:OnFileChanged", "hot-reload-failed", ex));
                        }
                    }
                    finally
                    {
                        _ = Interlocked.Exchange(ref _reloadPending, 0);
                    }
                });
            }
        }
    }

    /// <summary>Reloads the access list if either file changed since the last reload.</summary>
    public void CheckFileChanges()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            string blacklistPath = Path.Combine(Directories.ConfigurationDirectory, ConfigurationManager.Instance.Get<ConnectionBlacklistStoreOptions>().StoreFileName);
            string proxiesPath = Path.Combine(Directories.ConfigurationDirectory, ConfigurationManager.Instance.Get<TrustedProxyOptions>().StoreFileName);

            // Reload on any change to either file, not only on a newer write: deleting the blacklist, or replacing
            // it with a file whose write time is older, must take effect too.
            if (STAMP_OF(blacklistPath) != _blacklistStamp || STAMP_OF(proxiesPath) != _proxiesStamp)
            {
                // A file that could not be read keeps its old stamp, so the next poll tries again.
                if (!_accessList.Reload())
                {
                    return;
                }

                // Read after the reload, which recreates a missing file, so that recreation is not seen as a change.
                _blacklistStamp = STAMP_OF(blacklistPath);
                _proxiesStamp = STAMP_OF(proxiesPath);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted, new DiagnosticLog("NW.ConnectionGuard:Internal", "hot-reload-check-failed", ex));
            }
        }
    }

    private static DateTime STAMP_OF(string path)
        => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _pollJob?.Dispose();

        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
    }
}
