// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Nalix.Harness.Contracts.Wire;
using Nalix.Harness.Host.Application;
using Nalix.Harness.Host.Configuration;
using Nalix.Harness.Host.Domain;

namespace Nalix.Harness.Host;

/// <summary>
/// Entry point and in-process supervisor loop for <c>Nalix.Harness.Host</c>.
/// </summary>
internal static class Program
{
    public static async Task<int> Main()
    {
        HostOptions options = HostOptions.Parse();
        ServerConfigStore configStore = new(options);
        configStore.EnsureInitialized();

        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            _ = builder.SetMinimumLevel(LogLevel.Information)
                       .AddConsole();
        });

        ILogger logger = loggerFactory.CreateLogger("Nalix.Harness.Host");
        if (options.IsDefaultAdminKey)
        {
            Console.WriteLine($"[WARN] {HostOptions.AdminKeyVariable} is not set; using default development admin key.");
        }

        HarnessStateStore stateStore = new();
        HostSupervisorSignal supervisor = new(options.AdminKey);

        using CancellationTokenSource processCts = new();
        void OnProcessExit(object? _, EventArgs __)
        {
            try
            {
                if (!processCts.IsCancellationRequested)
                {
                    processCts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            OnProcessExit(null, EventArgs.Empty);
        };
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        try
        {
            while (!processCts.IsCancellationRequested)
            {
                using CancellationTokenSource generationCts = CancellationTokenSource.CreateLinkedTokenSource(processCts.Token);
                supervisor.BeginGeneration(generationCts);

                HostRuntime runtime = Startup.BuildHost(options, configStore, logger, stateStore, supervisor);
                await using (runtime.ConfigureAwait(false))
                {
                    string serverKeyHex = Startup.GetServerPublicKeyHex();
                    Console.WriteLine(
                        $"Nalix.Harness.Host gen={supervisor.ReloadGeneration} Wire=v{WireProtocol.Version} TCP=0.0.0.0:{ServerConfigStore.CurrentTcpPort} (ProxyV2={ServerConfigStore.IsTcpProxyProtocolEnabled}) WS=0.0.0.0:{ServerConfigStore.CurrentWebSocketPort}{ServerConfigStore.CurrentWebSocketPath} PubKey={serverKeyHex}");

                    try
                    {
                        await runtime.Application.RunAsync(generationCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (generationCts.IsCancellationRequested)
                    {
                    }
                }

                if (processCts.IsCancellationRequested)
                {
                    break;
                }

                ServerControlAction action = supervisor.PendingAction;
                if (action == ServerControlAction.ReloadRuntime)
                {
                    Console.WriteLine("Reloading Nalix runtime in-process...");
                    continue;
                }

                if (action == ServerControlAction.RestartProcess)
                {
                    Console.WriteLine("Exiting process for supervisor/Docker restart...");
                    return 0;
                }

                break;
            }
        }
        finally
        {
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        }

        Console.WriteLine("Nalix.Harness.Host stopped.");
        return 0;
    }
}
