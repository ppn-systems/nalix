// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Injection;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Environment.Time;
using Nalix.Framework.Tasks;
using Nalix.Network.Internal.Security;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;

namespace Nalix.Network.RateLimiting;

/// <summary>
/// High-performance per-endpoint concurrent connection limiter.
/// Uses a hybrid approach: a sealed class entry (<see cref="ConnectionLimitEntry"/>) holds
/// a mutable <see cref="ConnectionLimitInfo"/> struct protected by a per-entry lock,
/// plus a <see cref="System.Collections.Concurrent.ConcurrentQueue{T}"/> for rate-window tracking.
/// Supports automatic cleanup of stale entries to bound memory usage.
/// </summary>
[Injectable]
[SkipLocalsInit]
[DebuggerNonUserCode]
[Injectable(typeof(IConnectionGuard))]
[Injectable(typeof(IProofOfWorkPolicy))]
public sealed partial class ConnectionGuard : IConnectionGuard, IProofOfWorkPolicy
{
    #region Constants

    private const int MinReportCapacity = 128;
    private const int MaxReportCapacity = 4096;

    #endregion Constants

    #region Fields

    private readonly ConnectionQuotaOptions _config;
    private readonly TrustedProxyOptions _proxyConfig;
    private readonly ConnectionGuardOptions _protectionConfig;

    private readonly long _windowTicks;
    private readonly int _maxPerEndpoint;
    private readonly int _maxGlobalConnections;
    private readonly int _maxTrackedEndpoints;
    private readonly long _logSuppressWindowTicks;

    private readonly TimeSpan _cleanupInterval;
    private readonly TimeSpan _inactivityThreshold;
    private readonly NetworkAccessList _accessList;
    private readonly NetworkBanRepository _banRepository;
    private readonly SubnetQuotaTracker _subnetQuota;
    private readonly AccessListReloader _accessListReloader;
    private readonly ConnectionRateMeter _rateMeter = new();
    private readonly ConcurrentDictionary<SocketEndpoint, ConnectionLimitEntry> _map;
    private readonly EvictionSampler<SocketEndpoint, ConnectionLimitEntry> _evictionSampler;

    private int _disposed;
    private IRecurringHandle? _saveJob;
    private IRecurringHandle? _cleanupJob;
    private IRecurringHandle? _ewmaJob;

    /// <summary>
    /// Metrics for monitoring
    /// </summary>
    /// <summary>
    /// Metrics for monitoring
    /// </summary>
    private int _globalConnections;
    private long _totalConnectionAttempts;
    private long _totalRejections;
    private long _totalCleanedEntries;

    private int _peakGlobalConnections;
    private int _peakTrackedEndpoints;

    private readonly long _banCountDecayWindowTicks;

    #endregion Fields

    #region Properties

    /// <inheritdoc/>
    public byte CurrentDifficulty
    {
        get
        {
            if (!_config.EnableAdaptiveMode)
            {
                return _config.AdaptivePowMinDifficulty;
            }

            // Rate-based scale (0..1)
            double rate = _rateMeter.Rate;
            double rateScale;
            if (rate <= _config.AdaptivePowStartRate)
            {
                rateScale = 0.0;
            }
            else if (rate >= _config.AdaptivePowMaxRate)
            {
                rateScale = 1.0;
            }
            else
            {
                rateScale = (rate - _config.AdaptivePowStartRate) / (_config.AdaptivePowMaxRate - _config.AdaptivePowStartRate);
            }

            // Capacity-based scale (0..1)
            double capacityScale = 1.0;
            if (_config.EnableCapacityBasedPoW && _maxGlobalConnections > 0)
            {
                double loadFactor = (double)Volatile.Read(ref _globalConnections) / _maxGlobalConnections;
                if (loadFactor <= _config.CapacityPoWThreshold)
                {
                    capacityScale = 0.0;
                }
                else
                {
                    capacityScale = (loadFactor - _config.CapacityPoWThreshold) / (1.0 - _config.CapacityPoWThreshold);
                }
            }

            double finalScale = rateScale * capacityScale;
            double diffRange = _config.AdaptivePowMaxDifficulty - _config.AdaptivePowMinDifficulty;
            return (byte)(_config.AdaptivePowMinDifficulty + (diffRange * finalScale));
        }
    }

    /// <summary>
    /// Indicates whether the server is currently under attack based on the elevated Proof-of-Work difficulty.
    /// </summary>
    public bool IsUnderAttack => this.CurrentDifficulty > _config.AdaptivePowMinDifficulty;

    /// <summary>Gets the recurring name used for cleanup operations.</summary>
    public static readonly string RecurringName;

    #endregion Properties

    #region Constructors

    static ConnectionGuard() => RecurringName = "conn.limit";

    /// <summary>
    /// Initializes a new <see cref="ConnectionGuard"/> with optional configuration.
    /// </summary>
    /// <param name="config">Configuration options. If null, uses global configuration.</param>
    /// <exception cref="InternalErrorException">Thrown when configuration validation fails.</exception>
    public ConnectionGuard(ConnectionQuotaOptions? config = null)
    {
        _proxyConfig = ConfigurationManager.Instance.Get<TrustedProxyOptions>();
        _protectionConfig = ConfigurationManager.Instance.Get<ConnectionGuardOptions>();
        _config = config ?? ConfigurationManager.Instance.Get<ConnectionQuotaOptions>();

        _config.Validate();
        _proxyConfig.Validate();
        _protectionConfig.Validate();

        _cleanupInterval = _config.CleanupInterval;
        _inactivityThreshold = _config.InactivityThreshold;

        _windowTicks = _config.ConnectionRateWindow.Ticks;
        _maxPerEndpoint = _config.MaxConnectionsPerIpAddress;
        _maxGlobalConnections = _protectionConfig.MaxConnections;
        _maxTrackedEndpoints = _config.MaxTrackedEndpoints;
        _logSuppressWindowTicks = _protectionConfig.DDoSLogSuppressWindow.Ticks;

        _banRepository = new NetworkBanRepository();
        _accessList = new NetworkAccessList(_proxyConfig);
        _subnetQuota = new SubnetQuotaTracker(_config);
        _accessListReloader = new AccessListReloader(_accessList, TaskNaming.Recurring.CleanupJobId(RecurringName + ".reload", this.GetHashCode()));
        _map = new System.Collections.Concurrent.ConcurrentDictionary<SocketEndpoint, ConnectionLimitEntry>();
        _evictionSampler = new(_map, CAN_EVICT, static entry => Interlocked.Read(ref entry.LastSeenAtTicks));

        _banCountDecayWindowTicks = ConfigurationManager.Instance.Get<ConnectionBanStoreOptions>().BanCountDecayWindow.Ticks;

        _banRepository.Load(_map);

        this.INITIALIZE_METRICS();
        this.SCHEDULE_CLEANUP_JOB();
        _accessListReloader.Start();

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
        {
            string inactivityVal = _inactivityThreshold.ToString(null, CultureInfo.InvariantCulture);
            string cleanupVal = _cleanupInterval.ToString(null, CultureInfo.InvariantCulture);
            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.ConnectionGuard:Internal", $"init max-per-endpoint={_maxPerEndpoint.ToString(CultureInfo.InvariantCulture)} inactivity={inactivityVal} cleanup={cleanupVal}"));
        }
    }


    /// <summary>Initializes a new <see cref="ConnectionGuard"/> using global configuration.</summary>
    public ConnectionGuard() : this(config: null) { }

    #endregion Constructors

    #region Public API

    /// <summary>
    /// Safely decrements the connection counter without requiring an IConnection.
    /// Used for rollback when connection initialization fails after TryAccept succeeded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Release(IPEndPoint endPoint)
    {
        if (Volatile.Read(ref _disposed) != 0 || endPoint?.Address is null)
        {
            return;
        }

        this.RELEASE_GLOBAL_SLOT();
        _ = this.RELEASE_CONNECTION(SocketEndpoint.FromIpAddress(endPoint.Address), Clock.NowUtc());
    }

    /// <summary>
    /// Manually bans an IP address for a specified duration.
    /// This bypasses progressive limits and applies the ban immediately.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BanEndpoint(IPAddress address, TimeSpan duration)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, nameof(ConnectionGuard));
        ArgumentNullException.ThrowIfNull(address);

        if (_accessList.IsTrustedProxy(address))
        {
            return;
        }

        SocketEndpoint key = SocketEndpoint.FromIpAddress(address);
        long nowTicks = Clock.NowUtc().Ticks;

        // Saturate at DateTime.MaxValue: an "effectively permanent" duration such as TimeSpan.MaxValue
        // must not overflow into the past and silently lift the ban instead of applying it.
        long banUntilTicks = duration.Ticks > DateTime.MaxValue.Ticks - nowTicks
            ? DateTime.MaxValue.Ticks
            : nowTicks + duration.Ticks;

        while (true)
        {
            // Get the entry or create a new one if the IP address has never connected.
            ConnectionLimitEntry entry = _map.GetOrAdd(key, static _ => new ConnectionLimitEntry());

            // Update ban duration under lock to ensure BannedUntilTicks and LastBanTimeTicks are written atomically
            bool lockTaken = false;
            try
            {
                entry.SpinLock.Enter(ref lockTaken);
                if (entry.IsRemoved)
                {
                    continue; // Evicted meanwhile: a ban written here would be lost, so retry with a fresh entry
                }

                entry.BannedUntilTicks = banUntilTicks;
                entry.LastBanTimeTicks = nowTicks;
                break;
            }
            finally
            {
                if (lockTaken)
                {
                    entry.SpinLock.Exit();
                }
            }
        }

        // Mark as dirty so NetworkBanRepository saves it to a file in the next cycle
        _banRepository.MarkDirty();

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Security.Banned))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Security.Banned, new DiagnosticLog("NW.ConnectionGuard:BanEndpoint", $" address={address} banned-until={new DateTime(banUntilTicks, DateTimeKind.Utc)}"));
        }
    }

    /// <summary>
    /// Attempts to acquire a connection slot for the given endpoint.
    /// </summary>
    /// <param name="endPoint">The IP endpoint requesting connection.</param>
    /// <returns>True if connection is allowed; false if limit exceeded.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if limiter is disposed.</exception>
    /// <exception cref="ArgumentNullException">Thrown if IPEndPoint is null.</exception>"
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TryAccept(IPEndPoint endPoint)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, nameof(ConnectionGuard));
        ArgumentNullException.ThrowIfNull(endPoint);

        if (endPoint.Address is null)
        {
            _ = Interlocked.Increment(ref _totalConnectionAttempts);
            _ = Interlocked.Increment(ref _totalRejections);
            return false;
        }

        return this.TRY_ACCEPT(SocketEndpoint.FromIpAddress(endPoint.Address), endPoint);
    }

    /// <summary>
    /// Zero-allocation overload that accepts a <see cref="SocketEndpoint"/> directly.
    /// Fully zero-alloc on the reject path: no IPAddress, no IPEndPoint, no string.
    /// Used by the PROXY v2 parser which returns SocketEndpoint from raw bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryAccept(SocketEndpoint endpoint)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, nameof(ConnectionGuard));

        return this.TRY_ACCEPT(endpoint, source: null);
    }

    /// <summary>
    /// Handles connection closure event and decrements the connection counter.
    /// </summary>
    /// <param name="sender">Event sender (unused).</param>
    /// <param name="args">Connection event arguments.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Because it's required by the event signature")]
    public void OnConnectionClosed(object? sender, IConnectionEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (args?.Connection?.NetworkEndpoint is null)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog("NW.ConnectionGuard:OnConnectionClosed", "received-null args/connection/endpoint"));
            }
            return;
        }

        // Zero-alloc empty check: compare struct directly instead of materializing Address string.
        SocketEndpoint key = SocketEndpoint.FromNetworkEndpoint(args.Connection.NetworkEndpoint);
        if (key == SocketEndpoint.Empty)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog("NW.ConnectionGuard:OnConnectionClosed", "received-empty-address"));
            }
            return;
        }

        this.RELEASE_GLOBAL_SLOT();

        DateTime now = Clock.NowUtc();
        bool released = this.RELEASE_CONNECTION(key, now);

        if (released && _map.TryGetValue(key, out ConnectionLimitEntry? closedEntry) && closedEntry is not null)
        {
            long nowTicks = now.Ticks;

            if (args.Connection.UpTime < _config.ShortLivedThresholdMs && _config.ShortLivedThresholdMs > 0)
            {
                bool slLockTaken = false;
                try
                {
                    closedEntry.SpinLock.Enter(ref slLockTaken);
                    closedEntry.RecentConnectionTimestamps.Enqueue(nowTicks);
                }
                finally
                {
                    if (slLockTaken)
                    {
                        closedEntry.SpinLock.Exit();
                    }
                }
            }

            long windowTicks = _logSuppressWindowTicks;

            if (ThrottledEventGate.TryAcquire(
                    ref closedEntry.LastClosedLogTicks,
                    ref closedEntry.SuppressedClosedCount,
                    nowTicks, windowTicks,
                    out long suppressed))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Connections.Closed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Connections.Closed, new DiagnosticLog("NW.ConnectionGuard:OnConnectionClosed", $" endpoint={FormatEndpointForLog(key)} suppressed-count={suppressed}"));
                }
            }
        }
    }

    /// <summary>
    /// Checks if the provided endpoint belongs to a known trusted proxy.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsTrustedProxy(IPEndPoint? endPoint) => endPoint?.Address != null && _accessList.IsTrustedProxy(endPoint.Address);

    #endregion Public API

    /// <summary>
    /// Returns whether <see cref="TryAccept(IPEndPoint)"/> would refuse <paramref name="address"/> because it is
    /// blacklisted or under an active ban. Takes no slot and records no attempt.
    /// </summary>
    internal bool IsBannedOrBlacklisted(IPAddress address)
    {
        if (_accessList.IsBlacklisted(address))
        {
            return true;
        }

        // Loopback (when exempt) and trusted proxies are not held to bans, as in TryAccept.
        SocketEndpoint key = SocketEndpoint.FromIpAddress(address);
        if (this.IS_SUBNET_QUOTA_EXEMPT(key))
        {
            return false;
        }

        return _map.TryGetValue(key, out ConnectionLimitEntry? entry)
            && Interlocked.Read(ref entry.BannedUntilTicks) > Clock.NowUtc().Ticks;
    }

    /// <summary>
    /// Decides on one connection attempt. Allocates nothing on the reject path of a tracked endpoint.
    /// </summary>
    /// <param name="key">The client, in the form the maps are keyed by.</param>
    /// <param name="source">
    /// The endpoint as the socket reported it, for the logs only, or <see langword="null"/> when the caller only has
    /// <paramref name="key"/>.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TRY_ACCEPT(SocketEndpoint key, IPEndPoint? source)
    {
        _ = Interlocked.Increment(ref _totalConnectionAttempts);

        DateTime now = Clock.NowUtc();

        // 1. Invalid endpoint -> Reject. Empty, 0.0.0.0 and :: are not a client address, and every connection
        //    claiming one would otherwise share a single quota bucket. Checked on the normalized key, so 0.0.0.0 in
        //    its IPv4-mapped form (::ffff:0.0.0.0) is refused too instead of sharing the 0.0.0.0 bucket.
        if (key.IsUnspecified)
        {
            _ = Interlocked.Increment(ref _totalRejections);
            return false;
        }

        // 2. Blacklist -> Reject
        if (_accessList.IsBlacklisted(key))
        {
            _ = Interlocked.Increment(ref _totalRejections);
            return false;
        }

        if (!this.TRY_ACQUIRE_GLOBAL_SLOT())
        {
            _ = Interlocked.Increment(ref _totalRejections);
            return false;
        }

        long attempts = Interlocked.Read(ref _totalConnectionAttempts);
        if (attempts % 100 == 0)
        {
            _rateMeter.Update(ref _totalConnectionAttempts);
        }

        ConnectionAllowResult result = this.TRY_ACQUIRE_CONNECTION_SLOT(key, now);

        if (result.Allowed && !this.IS_SUBNET_QUOTA_EXEMPT(key))
        {
            if (!_subnetQuota.TryAcquire(key, now.Ticks))
            {
                _ = this.TRY_RELEASE_CONNECTION_SLOT(key, now);
                this.RELEASE_GLOBAL_SLOT();
                _ = Interlocked.Increment(ref _totalRejections);
                return false;
            }

            this.MARK_SUBNET_SLOT_HELD(key);
        }

        if (!result.Allowed)
        {
            this.RELEASE_GLOBAL_SLOT();
            _ = Interlocked.Increment(ref _totalRejections);

            // Throttled reject log: at most one per suppress window and IP
            if (_map.TryGetValue(key, out ConnectionLimitEntry? entry) && entry is not null)
            {
                if (ThrottledEventGate.TryAcquire(
                        ref entry.LastRejectLogTicks,
                        ref entry.SuppressedRejectCount,
                        now.Ticks, _logSuppressWindowTicks,
                        out long suppressed))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Connections.Rejected))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Connections.Rejected, new DiagnosticLog("NW.ConnectionGuard:TryAccept", $" endpoint={source?.ToString() ?? FormatEndpointForLog(key)} current={result.CurrentConnections} limit={_maxPerEndpoint} suppressed-count={suppressed}"));
                    }
                }
            }
        }
        else
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace, new DiagnosticLog("NW.ConnectionGuard:TryAccept", $"allow endpoint endpoint={source?.ToString() ?? FormatEndpointForLog(key)} current={result.CurrentConnections} limit={_maxPerEndpoint}"));
            }
        }

        return result.Allowed;
    }

    /// <summary>Counts one more connection against <see cref="ConnectionGuardOptions.MaxConnections"/>, when that limit is on.</summary>
    private bool TRY_ACQUIRE_GLOBAL_SLOT()
    {
        if (_maxGlobalConnections <= -1)
        {
            return true;
        }

        while (true)
        {
            int current = Volatile.Read(ref _globalConnections);
            if (current >= _maxGlobalConnections)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _globalConnections, current + 1, current) == current)
            {
                int newTotal = current + 1;
                int currentPeak;
                while (newTotal > (currentPeak = Volatile.Read(ref _peakGlobalConnections)))
                {
                    if (Interlocked.CompareExchange(ref _peakGlobalConnections, newTotal, currentPeak) == currentPeak)
                    {
                        break;
                    }
                }

                return true;
            }
        }
    }

    private void RELEASE_GLOBAL_SLOT()
    {
        if (_maxGlobalConnections > -1)
        {
            _ = Interlocked.Decrement(ref _globalConnections);
        }
    }

    #region IDisposable & IAsyncDisposable

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _cleanupJob?.Dispose();
            _saveJob?.Dispose();
            _ewmaJob?.Dispose();
            _accessListReloader.Dispose();

            if (_banRepository.IsEnabled)
            {
                _banRepository.Save(_map); // Save snapshot BEFORE clearing the map
            }

            _map.Clear();
            _subnetQuota.Clear();

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.ConnectionGuard:Dispose", "ConnectionGuard disposed"));
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Critical))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Critical, new DiagnosticLog("NW.ConnectionGuard:Dispose", "ConnectionGuard dispose-error", ex));
            }
        }

        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        this.Dispose();
        return ValueTask.CompletedTask;
    }

    #endregion IDisposable & IAsyncDisposable
}
