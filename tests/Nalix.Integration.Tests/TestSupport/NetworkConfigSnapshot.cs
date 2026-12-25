// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Nalix.Environment.Configuration;
using Nalix.Hosting;
using Nalix.Network.Options;

namespace Nalix.Integration.Tests.TestSupport;

/// <summary>
/// Captures the shared network option instances held by <see cref="ConfigurationManager"/> when it is created
/// and writes the captured values back when it is disposed, so a test can raise limits without leaking them.
/// </summary>
internal sealed class NetworkConfigSnapshot : IDisposable
{
    private readonly List<(object Instance, PropertyInfo Property, object? Value)> _saved = [];

    public NetworkConfigSnapshot()
    {
        this.Capture(ConfigurationManager.Instance.Get<ConnectionGuardOptions>());
        this.Capture(ConfigurationManager.Instance.Get<ConnectionQuotaOptions>());
        this.Capture(ConfigurationManager.Instance.Get<NetworkSocketOptions>());
        this.Capture(ConfigurationManager.Instance.Get<NetworkWebSocketOptions>());
        this.Capture(ConfigurationManager.Instance.Get<DatagramOptions>());
    }

    /// <summary>
    /// Runs the Nalix.Hosting module initializer, waits for the configuration reload it triggers, then captures.
    /// </summary>
    /// <remarks>
    /// The initializer switches to <c>server.ini</c> and flushes it. The file watcher then re-binds every option
    /// from that file about 300 ms later, which silently discards values a test has set in code meanwhile. A test
    /// that is the first in the process to use the host must let that happen before it sets anything.
    /// </remarks>
    /// <exception cref="TimeoutException">The configuration file was not reloaded in time.</exception>
    public static async Task<NetworkConfigSnapshot> CaptureAfterHostingBootstrapAsync()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(NetworkApplication).Module.ModuleHandle);

        ConfigurationManager configuration = ConfigurationManager.Instance;
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (File.GetLastWriteTimeUtc(configuration.ConfigFilePath) > configuration.LastReloadTime)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"'{configuration.ConfigFilePath}' was written but never reloaded.");
            }

            await Task.Delay(20);
        }

        return new NetworkConfigSnapshot();
    }

    public void Dispose()
    {
        foreach ((object instance, PropertyInfo property, object? value) in _saved)
        {
            property.SetValue(instance, value);
        }

        _saved.Clear();
    }

    private void Capture(object instance)
    {
        foreach (PropertyInfo property in instance.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0)
            {
                _saved.Add((instance, property, property.GetValue(instance)));
            }
        }
    }
}
