// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Text;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nalix.Identity.Internal;

internal sealed class JwksCache : IDisposable
{
    private const int MaxJwksPayloadBytes = 128 * 1024;
    private const int MinRsaModulusBytes = 256;
    private const int MaxRsaModulusBytes = 1024;
    private const int MaxRsaExponentBytes = 16;

    private readonly Uri _jwksUri;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _cacheDuration;
    private readonly TimeSpan _refreshCooldown;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private JwksSnapshot _snapshot = JwksSnapshot.Empty;
    private bool _disposed;
    private long _expiresAtUtcTicks;
    private long _nextForcedRefreshUtcTicks;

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

    public bool TryGetCachedKey(ReadOnlySpan<char> kid, out JwksKey? key, out bool shouldRefreshAsync)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (kid.IsEmpty)
        {
            key = null;
            shouldRefreshAsync = false;
            return false;
        }

        long nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        long expiresTicks = Volatile.Read(ref _expiresAtUtcTicks);
        JwksSnapshot snapshot = Volatile.Read(ref _snapshot);

        if (nowTicks < expiresTicks && snapshot.Lookup.TryGetValue(kid, out key))
        {
            shouldRefreshAsync = false;
            return true;
        }

        bool isExpired = nowTicks >= expiresTicks;
        if (!isExpired && nowTicks < Volatile.Read(ref _nextForcedRefreshUtcTicks))
        {
            // Cooldown prevents unauthenticated callers from forcing outbound HTTPS calls via random kid values.
            key = null;
            shouldRefreshAsync = false;
            return false;
        }

        key = null;
        shouldRefreshAsync = true;
        return false;
    }

    public ValueTask<JwksKey?> GetKeyAsync(string kid, CancellationToken cancellationToken = default)
    {
        if (this.TryGetCachedKey(kid.AsSpan(), out JwksKey? cached, out bool shouldRefreshAsync))
        {
            return new ValueTask<JwksKey?>(cached);
        }

        return shouldRefreshAsync
            ? this.REFRESH_AND_GET_KEY_ASYNC(kid, cancellationToken)
            : new ValueTask<JwksKey?>((JwksKey?)null);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _snapshot.Dispose();
        _snapshot = JwksSnapshot.Empty;
        _refreshLock.Dispose();
    }

    private async ValueTask<JwksKey?> REFRESH_AND_GET_KEY_ASYNC(string kid, CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.TryGetCachedKey(kid.AsSpan(), out JwksKey? cached, out bool shouldRefreshAsync))
            {
                return cached;
            }

            if (!shouldRefreshAsync)
            {
                return null;
            }

            long nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            await this.REFRESH_CORE_ASYNC(nowTicks, cancellationToken).ConfigureAwait(false);
            return Volatile.Read(ref _snapshot).Keys.TryGetValue(kid, out JwksKey? refreshed) ? refreshed : null;
        }
        finally
        {
            _ = _refreshLock.Release();
        }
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
            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            using PooledPayload payload = await HttpPayloadBuffer.ReadBoundedAsync(
                response.Content,
                MaxJwksPayloadBytes,
                zeroOnDispose: false,
                cancellationToken).ConfigureAwait(false);
            if (!payload.IsValid)
            {
                return;
            }

            FrozenDictionary<string, JwksKey> parsed = ParseJwks(payload.Span);
            if (parsed.Count > 0)
            {
                JwksSnapshot next = new(parsed);
                JwksSnapshot previous = Interlocked.Exchange(ref _snapshot, next);
                Volatile.Write(ref _expiresAtUtcTicks, _timeProvider.GetUtcNow().UtcTicks + _cacheDuration.Ticks);
                previous.Dispose();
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

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of created JwksKey instances transfers to the returned FrozenDictionary and JwksSnapshot.")]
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
                    if (map.TryGetValue(kid!, out JwksKey? superseded))
                    {
                        superseded.Dispose();
                    }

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

        bool isRsa = false;
        bool isEc = false;
        bool isSigUse = true;
        bool isP256 = false;
        byte[]? modulus = null;
        byte[]? exponent = null;
        byte[]? xBytes = null;
        byte[]? yBytes = null;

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
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    isRsa = reader.ValueTextEquals("RSA"u8);
                    isEc = !isRsa && reader.ValueTextEquals("EC"u8);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("use"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    isSigUse = reader.ValueSpan.IsEmpty || reader.ValueTextEquals("sig"u8);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("crv"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    isP256 = reader.ValueTextEquals("P-256"u8);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("n"u8))
            {
                modulus = READ_BASE64_URL_BYTES(ref reader, MaxRsaModulusBytes + 1, stripLeadingZero: true);
            }
            else if (reader.ValueTextEquals("e"u8))
            {
                exponent = READ_BASE64_URL_BYTES(ref reader, MaxRsaExponentBytes, stripLeadingZero: false);
            }
            else if (reader.ValueTextEquals("x"u8))
            {
                xBytes = READ_BASE64_URL_BYTES(ref reader, 32, stripLeadingZero: false);
            }
            else if (reader.ValueTextEquals("y"u8))
            {
                yBytes = READ_BASE64_URL_BYTES(ref reader, 32, stripLeadingZero: false);
            }
            else if (reader.Read())
            {
                reader.Skip();
            }
        }

        if (string.IsNullOrEmpty(kid) || !isSigUse)
        {
            return false;
        }

        if (isRsa &&
            modulus is not null &&
            exponent is not null &&
            modulus.Length is >= MinRsaModulusBytes and <= MaxRsaModulusBytes &&
            exponent.Length is >= 1 and <= MaxRsaExponentBytes)
        {
            key = JwksKey.CreateRsa(modulus, exponent);
            return true;
        }

        if (isEc &&
            isP256 &&
            xBytes is not null &&
            yBytes is not null &&
            xBytes.Length == 32 &&
            yBytes.Length == 32)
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

    private static byte[]? READ_BASE64_URL_BYTES(
        ref Utf8JsonReader reader,
        int maxDecodedBytes,
        bool stripLeadingZero)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return null;
        }

        if (!reader.ValueIsEscaped && !reader.HasValueSequence)
        {
            ReadOnlySpan<byte> utf8 = reader.ValueSpan;
            if (utf8.IsEmpty || Base64Url.GetMaxDecodedLength(utf8.Length) > maxDecodedBytes + 4)
            {
                return null;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(maxDecodedBytes + 4);
            try
            {
                if (!Base64Url.TryDecodeFromUtf8(utf8, rented, out int written) || written == 0 || written > maxDecodedBytes)
                {
                    return null;
                }

                ReadOnlySpan<byte> decoded = rented.AsSpan(0, written);
                if (stripLeadingZero && decoded.Length > 1 && decoded[0] == 0)
                {
                    decoded = decoded[1..];
                }

                return decoded.ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        string? text = reader.GetString();
        if (string.IsNullOrEmpty(text) || Base64Url.GetMaxDecodedLength(text.Length) > maxDecodedBytes + 4)
        {
            return null;
        }

        byte[] fallbackRented = ArrayPool<byte>.Shared.Rent(maxDecodedBytes + 4);
        try
        {
            if (!Base64Url.TryDecodeFromChars(text, fallbackRented, out int written) || written == 0 || written > maxDecodedBytes)
            {
                return null;
            }

            ReadOnlySpan<byte> decoded = fallbackRented.AsSpan(0, written);
            if (stripLeadingZero && decoded.Length > 1 && decoded[0] == 0)
            {
                decoded = decoded[1..];
            }

            return decoded.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(fallbackRented);
        }
    }

    private sealed class JwksSnapshot : IDisposable
    {
        public static readonly JwksSnapshot Empty = new(FrozenDictionary<string, JwksKey>.Empty);

        public FrozenDictionary<string, JwksKey> Keys { get; }

        public FrozenDictionary<string, JwksKey>.AlternateLookup<ReadOnlySpan<char>> Lookup { get; }

        public JwksSnapshot(FrozenDictionary<string, JwksKey> keys)
        {
            this.Keys = keys;
            this.Lookup = keys.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        public void Dispose()
        {
            if (ReferenceEquals(this, Empty))
            {
                return;
            }

            foreach (JwksKey key in this.Keys.Values)
            {
                key.Dispose();
            }
        }
    }
}

internal sealed class JwksKey : IDisposable
{
    private readonly byte[]? _modulus;
    private readonly byte[]? _exponent;
    private readonly byte[]? _x;
    private readonly byte[]? _y;
    private RSA? _pooledRsa;
    private ECDsa? _pooledEcdsa;
    private int _disposed;

    private JwksKey(bool isRsa, byte[]? modulus, byte[]? exponent, byte[]? x, byte[]? y)
    {
        this.IsRsa = isRsa;
        _modulus = modulus;
        _exponent = exponent;
        _x = x;
        _y = y;
    }

    public bool IsRsa { get; }

    public int ExpectedSignatureBytes => this.IsRsa ? _modulus!.Length : 64;

    public static JwksKey CreateRsa(byte[] modulus, byte[] exponent) => new(true, modulus, exponent, null, null);

    public static JwksKey CreateEcP256(byte[] x, byte[] y) => new(false, null, null, x, y);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Checked-out RSA/ECDsa handle is returned to the single-slot pool or disposed in finally.")]
    public bool VerifyHash(ReadOnlySpan<byte> sha256Hash, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != this.ExpectedSignatureBytes)
        {
            return false;
        }

        if (this.IsRsa)
        {
            RSA? rsa = Interlocked.Exchange(ref _pooledRsa, null);
            if (rsa is null)
            {
                rsa = RSA.Create();
                rsa.ImportParameters(this.TO_RSA_PARAMETERS());
            }

            try
            {
                return rsa.VerifyHash(sha256Hash, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            catch (CryptographicException)
            {
                return false;
            }
            finally
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    Interlocked.CompareExchange(ref _pooledRsa, rsa, null) is not null)
                {
                    rsa.Dispose();
                }
            }
        }

        ECDsa? ecdsa = Interlocked.Exchange(ref _pooledEcdsa, null);
        if (ecdsa is null)
        {
            ecdsa = ECDsa.Create();
            ecdsa.ImportParameters(this.TO_EC_PARAMETERS());
        }

        try
        {
            return ecdsa.VerifyHash(sha256Hash, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                Interlocked.CompareExchange(ref _pooledEcdsa, ecdsa, null) is not null)
            {
                ecdsa.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _pooledRsa, null)?.Dispose();
        Interlocked.Exchange(ref _pooledEcdsa, null)?.Dispose();
    }

    private RSAParameters TO_RSA_PARAMETERS() => new()
    {
        Modulus = _modulus,
        Exponent = _exponent
    };

    private ECParameters TO_EC_PARAMETERS() => new()
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint
        {
            X = _x,
            Y = _y
        }
    };
}
