// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Time;
using Nalix.Network.RateLimiting;

namespace Nalix.Network.Internal.Security;

/// <summary>
/// Renders the state of a <see cref="ConnectionGuard"/> as text or JSON.
/// </summary>
internal static class ConnectionGuardReportFormatter
{
    /// <summary>Renders the human-readable report. Sorts <paramref name="snapshot"/> in place, busiest endpoint first.</summary>
    public static string Format(in ConnectionGuardState state, List<KeyValuePair<INetworkEndpoint, ConnectionGuard.ConnectionLimitInfo>> snapshot)
    {
        snapshot.Sort(static (a, b) =>
        {
            int byCurrent = b.Value.CurrentConnections.CompareTo(a.Value.CurrentConnections);
            return byCurrent != 0 ? byCurrent : b.Value.TotalConnectionsToday.CompareTo(a.Value.TotalConnectionsToday);
        });

        StringBuilder sb = new(512);
        APPEND_REPORT_HEADER(sb, state);
        APPEND_CONNECTION_DETAILS(sb, snapshot);
        return sb.ToString();
    }

    /// <summary>Writes the report as one JSON object.</summary>
    public static void WriteJson(Utf8JsonWriter writer, in ConnectionGuardState state)
    {
        writer.WriteStartObject();
        writer.WriteString("UtcNow", Clock.NowUtc());
        writer.WriteNumber("MaxPerEndpoint", state.MaxPerEndpoint);
        writer.WriteNumber("CleanupIntervalSeconds", state.CleanupInterval.TotalSeconds);
        writer.WriteNumber("InactivityThresholdSeconds", state.InactivityThreshold.TotalSeconds);
        writer.WriteNumber("TrackedEndpoints", state.TrackedEndpoints);
        writer.WriteNumber("PeakTrackedEndpoints", state.PeakTrackedEndpoints);
        writer.WriteNumber("TotalConcurrent", state.TotalConcurrent);
        writer.WriteNumber("TotalAttempts", state.TotalAttempts);
        writer.WriteNumber("TotalRejections", state.TotalRejections);
        writer.WriteNumber("TotalCleaned", state.TotalCleaned);
        writer.WriteNumber("RejectionRate", state.TotalAttempts > 0 ? (state.TotalRejections * 100.0 / state.TotalAttempts) : 0.0);

        writer.WriteNumber("SubnetTrackedV4", state.TrackedSubnetsV4);
        writer.WriteNumber("SubnetTrackedV6", state.TrackedSubnetsV6);
        writer.WriteNumber("GlobalConnections", state.GlobalConnections);
        writer.WriteNumber("PeakGlobalConnections", state.PeakGlobalConnections);
        writer.WriteNumber("MaxGlobalConnections", state.MaxGlobalConnections);
        writer.WriteNumber(nameof(ConnectionGuard.CurrentDifficulty), state.CurrentDifficulty);
        writer.WriteNumber("EWMARate", state.AttemptRate);
        writer.WriteBoolean("AdaptiveActive", state.AdaptiveActive);

        writer.WriteEndObject();
    }

    private static void APPEND_REPORT_HEADER(StringBuilder sb, in ConnectionGuardState state)
    {
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"[{Clock.NowUtc():yyyy-MM-dd HH:mm:ss}] ConnectionGuard Status:");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"MaxPerEndpoint     : {state.MaxPerEndpoint}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"CleanupInterval    : {state.CleanupInterval.TotalSeconds:F0}s");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"InactivityThreshold: {state.InactivityThreshold.TotalSeconds:F0}s");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"TrackedEndpoints   : {state.TrackedEndpoints}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"TotalConcurrent    : {state.TotalConcurrent}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"TotalAttempts      : {state.TotalAttempts:N0}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"TotalRejections    : {state.TotalRejections:N0}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"TotalCleaned       : {state.TotalCleaned:N0}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"EWMARate           : {state.AttemptRate:F2} req/s");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Subnets Tracked    : v4={state.TrackedSubnetsV4}, v6={state.TrackedSubnetsV6}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Global Connections : {state.GlobalConnections} / {state.MaxGlobalConnections}");

        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Adaptive Limits    : {(state.AdaptiveActive ? "ACTIVE (Throttled)" : "Normal")}");

        if (state.TotalAttempts > 0)
        {
            double rejectionRate = state.TotalRejections * 100.0 / state.TotalAttempts;
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"RejectionRate      : {rejectionRate:F2}%");
        }

        _ = sb.AppendLine();
    }

    private static void APPEND_CONNECTION_DETAILS(StringBuilder sb, List<KeyValuePair<INetworkEndpoint, ConnectionGuard.ConnectionLimitInfo>> snapshot)
    {
        _ = sb.AppendLine("Top Endpoints by CurrentConnections:");
        _ = sb.AppendLine("---------------------------------------------------------------");
        _ = sb.AppendLine("Endpoint                   | Current | Today     | LastUtc     ");
        _ = sb.AppendLine("---------------------------------------------------------------");

        if (snapshot.Count == 0)
        {
            _ = sb.AppendLine("(no tracked endpoints)");
        }
        else
        {
            APPEND_TOP_ENDPOINTS(sb, snapshot, maxRows: 100);
        }

        _ = sb.AppendLine("---------------------------------------------------------------");
    }

    private static void APPEND_TOP_ENDPOINTS(StringBuilder sb, List<KeyValuePair<INetworkEndpoint, ConnectionGuard.ConnectionLimitInfo>> snapshot, int maxRows)
    {
        int rows = 0;

        foreach (KeyValuePair<INetworkEndpoint, ConnectionGuard.ConnectionLimitInfo> kvp in snapshot)
        {
            if (rows++ >= maxRows)
            {
                break;
            }

#pragma warning disable NALIX072 // On-demand report text, not a hot path.
            string address = kvp.Key.Address ?? "unknown";
#pragma warning restore NALIX072
            ConnectionGuard.ConnectionLimitInfo info = kvp.Value;

            string addressCol = address.Length > 27
                ? $"{address[..27]}\u2026"
                : address.PadRight(27);

            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"{addressCol} | {info.CurrentConnections,7} | {info.TotalConnectionsToday,9} | {info.LastConnectionTime:u}");
        }
    }
}
