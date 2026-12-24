// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Nalix.Abstractions;
using Nalix.Network.Internal.Metrics;

namespace Nalix.Network.Protocols;

public abstract partial class Protocol : IReportable
{
    #region Properties

    /// <summary>The counters behind the figures of this protocol. A listener gives them to the connections it wires.</summary>
    internal ProtocolStatistics Statistics { get; } = new();

    /// <summary>
    /// Errors recorded on the protocol's connections (<c>IncrementErrorCount</c>), plus failures while accepting a
    /// connection, in the frame processor and in post-processing.
    /// </summary>
    /// <remarks>
    /// Errors recorded on a connection and exceptions that leave the frame processor are counted only for connections
    /// that a listener wired to this protocol. Failures in <see cref="OnAccept"/> and in post-processing are counted by
    /// the protocol itself, whoever wired the connection. An exception that leaves the frame processor is not recorded on
    /// the connection. The count is kept after a connection closes.
    /// </remarks>
    public ulong TotalErrors => this.Statistics.Errors;

    /// <summary>
    /// Messages received: complete messages handed to the frame processor, a fragmented one counting once.
    /// </summary>
    /// <remarks>
    /// Received messages are counted only for connections that a listener wired to this protocol. Frames refused by a
    /// full queue are not messages; they are in the dropped-packet counters instead. Sent messages are reported as
    /// <c>TotalMessagesSent</c> by <see cref="WriteReportData"/> and <see cref="GenerateReport"/>.
    /// </remarks>
    public ulong TotalMessages => this.Statistics.Received;

    #endregion Properties

    #region Public Methods

    /// <summary>
    /// Generates a human-readable report describing the current protocol state.
    /// </summary>
    /// <returns>A formatted string containing the protocol status report.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public virtual string GenerateReport()
    {
        StringBuilder sb = new(128);
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] Protocol Status:");
        _ = sb.AppendLine("--------------------------------------------");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Is Disposed             : {_isDisposed}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Messages          : {this.TotalMessages}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Messages Sent     : {this.Statistics.Sent}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Errors            : {this.TotalErrors}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Is Accepting            : {this.IsAccepting}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Keep Connections Open   : {this.KeepConnectionOpen}");
        _ = sb.AppendLine("--------------------------------------------");
        _ = sb.AppendLine();

        return sb.ToString();
    }

    /// <inheritdoc/>
    public virtual void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        writer.WriteString("UtcNow", DateTime.UtcNow);
        writer.WriteBoolean("IsDisposed", _isDisposed != 0);
        writer.WriteNumber(nameof(this.TotalMessages), this.TotalMessages);
        writer.WriteNumber("TotalMessagesSent", this.Statistics.Sent);
        writer.WriteNumber(nameof(this.TotalErrors), this.TotalErrors);
        writer.WriteBoolean(nameof(this.IsAccepting), this.IsAccepting);
        writer.WriteBoolean(nameof(this.KeepConnectionOpen), this.KeepConnectionOpen);
        writer.WriteEndObject();
    }

    #endregion Public Methods
}
