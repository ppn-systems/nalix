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
    #region Fields

    private readonly StripedCounter _totalErrors = new();
    private readonly StripedCounter _totalMessages = new();
    private readonly StripedCounter _totalMessagesSent = new();

    #endregion Fields

    #region Properties

    /// <summary>
    /// Errors recorded on the protocol's connections (<c>IncrementErrorCount</c>),
    /// plus failures while accepting a connection, in the frame processor and in post-processing.
    /// </summary>
    /// <remarks>
    /// An exception that leaves the frame processor counts once here and is not recorded on the connection. The count
    /// is kept after a connection closes. Only connections that a listener wired to this protocol are counted.
    /// </remarks>
    public ulong TotalErrors => (ulong)_totalErrors.Sum();

    /// <summary>
    /// Messages received: complete messages handed to the frame processor, a fragmented one counting once.
    /// </summary>
    /// <remarks>
    /// Frames refused by a full queue are not messages; they are in the dropped-packet counters instead. Sent
    /// messages are reported as <c>TotalMessagesSent</c> by <see cref="WriteReportData"/> and
    /// <see cref="GenerateReport"/>.
    /// </remarks>
    public ulong TotalMessages => (ulong)_totalMessages.Sum();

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
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Messages Sent     : {_totalMessagesSent.Sum()}");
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
        writer.WriteNumber("TotalMessagesSent", _totalMessagesSent.Sum());
        writer.WriteNumber(nameof(this.TotalErrors), this.TotalErrors);
        writer.WriteBoolean(nameof(this.IsAccepting), this.IsAccepting);
        writer.WriteBoolean(nameof(this.KeepConnectionOpen), this.KeepConnectionOpen);
        writer.WriteEndObject();
    }

    #endregion Public Methods

    #region Internal Methods

    /// <summary>Counts one message handed to the frame processor. Called on the receive path.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CountReceivedMessage() => _totalMessages.Increment();

    /// <summary>Counts one error.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CountError() => _totalErrors.Increment();

    #endregion Internal Methods
}
