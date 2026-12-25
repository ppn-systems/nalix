// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Hosting;
using Nalix.Observability.Internal;
using Nalix.Observability.Internal.Events;
using Nalix.Observability.Internal.History;

namespace Nalix.Observability;

/// <summary>
/// Provides extension methods to register observability features.
/// </summary>
public static class ObservabilityApplicationBuilderExtensions
{
    /// <summary>
    /// Registers the observability handlers with default options (history recording on).
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="privateKeyPath">
    /// Optional path of the administrative key file. When omitted, <see cref="ObservabilityKey.DefaultPath"/> is used.
    /// </param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseObservability(this INetworkApplicationBuilder builder, string? privateKeyPath = null)
        => builder.UseObservability(options => options.PrivateKeyPath = privateKeyPath);

    /// <summary>
    /// Registers the observability handlers and, unless disabled, starts recording metric history to disk.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configure">Configures key location and history recording.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseObservability(this INetworkApplicationBuilder builder, Action<ObservabilityOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        ObservabilityOptions options = new();
        configure(options);

        // First, so that the warnings of the rest of the start-up are seen.
        if (options.EventsEnabled)
        {
            EventSubscription.Start();
        }
        else
        {
            EventSubscription.Stop();
        }

        ObservabilityKey.Load(options.PrivateKeyPath ?? ObservabilityKey.DefaultPath);
        ObservabilityLimits.PayloadBudget = options.MaxPayloadBytes;
        ExceptionCounter.Start();

        if (options.HistoryEnabled)
        {
            _ = builder.AddListener(() => new HistoryRecorderLifecycleListener(options));
        }

        _ = builder.MapHandlers<ObservabilityAccessHandlers>();
        _ = builder.MapHandlers<RuntimeObservationHandlers>();

        return builder;
    }

    private sealed class HistoryRecorderLifecycleListener(ObservabilityOptions options) : Nalix.Abstractions.Networking.IListener
    {
        public void Activate(System.Threading.CancellationToken cancellationToken = default)
            => HistoryRecorder.Start(options);

        public void Deactivate(System.Threading.CancellationToken cancellationToken = default)
            => HistoryRecorder.Current?.Dispose();

        public string GenerateReport()
            => HistoryRecorder.Current is null ? "HistoryRecorder: inactive" : $"HistoryRecorder: active ({HistoryRecorder.Current.Directory})";

        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);
            writer.WriteStartObject();
            writer.WriteBoolean("active", HistoryRecorder.Current is not null);
            writer.WriteEndObject();
        }

        public void Dispose()
            => HistoryRecorder.Current?.Dispose();
    }
}
