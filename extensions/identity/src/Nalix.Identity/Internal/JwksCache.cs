// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Text;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nalix.Identity.Internal;

internal sealed class JwksCache : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _jwksUri;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheDuration;
    private readonly TimeSpan _refreshCooldown;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private volatile FrozenDictionary<string, JwksKey> _keys = FrozenDictionary<string, JwksKey>.Empty;
    private long _expiresAtUtcTicks;
    private long _nextForcedRefreshUtcTicks;
    private bool _disposed;

    public JwksCache(
        HttpClient httpClient,
        Uri jwksUri,
        TimeProvider timeProvider,
        TimeSpan cacheDuration,
        TimeSpan refreshCooldown)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(jwksUri);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _httpClient = httpClient;
        _jwksUri = jwksUri;
        _timeProvider = timeProvider;
        _cacheDuration = cacheDuration > TimeSpan.Zero ? cacheDuration : TimeSpan.FromHours(12);
        _refreshCooldown = refreshCooldown >= TimeSpan.Zero ? refreshCooldown : TimeSpan.FromMinutes(5);
    }

    public async ValueTask<JwksKey?> GetKeyAsync(string kid, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrEmpty(kid))
        {
            return null;
        }

        long nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        FrozenDictionary<string, JwksKey> snapshot = _keys;
        if (nowTicks < Volatile.Read(ref _expiresAtUtcTicks) && snapshot.TryGetValue(kid, out JwksKey? cached))
        {
            return cached;
        }

        bool isExpired = nowTicks >= Volatile.Read(ref _expiresAtUtcTicks);
        if (!isExpired && nowTicks < Volatile.Read(ref _nextForcedRefreshUtcTicks))
        {
            // Cooldown prevents unauthenticated callers from forcing outbound HTTPS calls via random kid values.
            return null;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            snapshot = _keys;
            if (nowTicks < Volatile.Read(ref _expiresAtUtcTicks) && snapshot.TryGetValue(kid, out cached))
            {
                return cached;
            }

            isExpired = nowTicks >= Volatile.Read(ref _expiresAtUtcTicks);
            if (!isExpired && nowTicks < Volatile.Read(ref _nextForcedRefreshUtcTicks))
            {
                return null;
            }

            await this.REFRESH_CORE_ASYNC(nowTicks, cancellationToken).ConfigureAwait(false);
            return _keys.TryGetValue(kid, out JwksKey? refreshed) ? refreshed : null;
        }
        finally
        {
            _ = _refreshLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshLock.Dispose();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "JWKS refresh failure keeps previously cached keys when still needed or fails closed.")]
    private async ValueTask REFRESH_CORE_ASYNC(long nowTicks, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _nextForcedRefreshUtcTicks, nowTicks + _refreshCooldown.Ticks);

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, _jwksUri);
            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            FrozenDictionary<string, JwksKey> parsed = ParseJwks(payload);
            if (parsed.Count > 0)
            {
                _keys = parsed;
                Volatile.Write(ref _expiresAtUtcTicks, _timeProvider.GetUtcNow().UtcTicks + _cacheDuration.Ticks);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep existing snapshot if any; cooldown still throttles retries.
        }
    }

    internal static FrozenDictionary<string, JwksKey> ParseJwks(ReadOnlySpan<byte> json)
    {
        Dictionary<string, JwksKey> map = new(StringComparer.Ordinal);
        Utf8JsonReader reader = new(json);

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return FrozenDictionary<string, JwksKey>.Empty;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            bool isKeys = reader.ValueTextEquals("keys"u8);
            if (!reader.Read())
            {
                break;
            }

            if (!isKeys)
            {
                reader.Skip();
                continue;
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                reader.Skip();
                continue;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                if (TRY_READ_KEY(ref reader, out string? kid, out JwksKey? key))
                {
                    map[kid!] = key!;
                }
            }
        }

        return map.Count == 0
            ? FrozenDictionary<string, JwksKey>.Empty
            : map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool TRY_READ_KEY(ref Utf8JsonReader reader, out string? kid, out JwksKey? key)
    {
        kid = null;
        key = null;

        string? kty = null;
        string? use = null;
        string? crv = null;
        string? n = null;
        string? e = null;
        string? x = null;
        string? y = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("kid"u8))
            {
                kid = READ_STRING(ref reader);
            }
            else if (reader.ValueTextEquals("kty"u8))
            {
                kty = READ_STRING(ref reader);
            }
            else if (reader.ValueTextEquals("use"u8))
            {
                use = READ_STRING(ref reader);
            }
            else if (reader.ValueTextEquals("crv"u8))
            {
                crv = READ_STRING(ref reader);
            }
            else if (reader.ValueTextEquals("n"u8))
            {
                n = READ_STRING(ref reader);
            }
            else if (reader.ValueTextEquals("e"u8))
            {
                e = READ_STRING(ref reader);
            }
            else if (reader.ValueTextEquals("x"u8))
            {
                x = READ_STRING(ref reader);
            }
            else if (reader.ValueTextEquals("y"u8))
            {
                y = READ_STRING(ref reader);
            }
            else if (reader.Read())
            {
                reader.Skip();
            }
        }

        if (string.IsNullOrEmpty(kid))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(use) && !string.Equals(use, "sig", StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(kty, "RSA", StringComparison.Ordinal) &&
            TRY_DECODE_BASE64_URL(n, out byte[]? modulus) &&
            TRY_DECODE_BASE64_URL(e, out byte[]? exponent))
        {
            key = JwksKey.CreateRsa(modulus!, exponent!);
            return true;
        }

        if (string.Equals(kty, "EC", StringComparison.Ordinal) &&
            string.Equals(crv, "P-256", StringComparison.Ordinal) &&
            TRY_DECODE_BASE64_URL(x, out byte[]? xBytes) &&
            TRY_DECODE_BASE64_URL(y, out byte[]? yBytes) &&
            xBytes!.Length == 32 &&
            yBytes!.Length == 32)
        {
            key = JwksKey.CreateEcP256(xBytes, yBytes);
            return true;
        }

        return false;
    }

    private static string? READ_STRING(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        reader.Skip();
        return null;
    }

    private static bool TRY_DECODE_BASE64_URL(string? encoded, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrEmpty(encoded))
        {
            return false;
        }

        try
        {
            bytes = Base64Url.DecodeFromChars(encoded);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

internal sealed class JwksKey
{
    private readonly byte[]? _modulus;
    private readonly byte[]? _exponent;
    private readonly byte[]? _x;
    private readonly byte[]? _y;

    private JwksKey(bool isRsa, byte[]? modulus, byte[]? exponent, byte[]? x, byte[]? y)
    {
        this.IsRsa = isRsa;
        _modulus = modulus;
        _exponent = exponent;
        _x = x;
        _y = y;
    }

    public bool IsRsa { get; }

    public static JwksKey CreateRsa(byte[] modulus, byte[] exponent) => new(true, modulus, exponent, null, null);

    public static JwksKey CreateEcP256(byte[] x, byte[] y) => new(false, null, null, x, y);

    public RSAParameters ToRsaParameters() => new()
    {
        Modulus = _modulus,
        Exponent = _exponent
    };

    public ECParameters ToEcParameters() => new()
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint
        {
            X = _x,
            Y = _y
        }
    };
}
