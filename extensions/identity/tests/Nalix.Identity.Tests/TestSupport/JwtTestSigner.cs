// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nalix.Identity.Tests.TestSupport;

internal sealed class JwtTestSigner : IDisposable
{
    private readonly RSA? _rsa;
    private readonly ECDsa? _ecdsa;

    private JwtTestSigner(string kid, RSA? rsa, ECDsa? ecdsa)
    {
        this.Kid = kid;
        _rsa = rsa;
        _ecdsa = ecdsa;
    }

    public string Kid { get; }

    public string Algorithm => _rsa is not null ? "RS256" : "ES256";

    public static JwtTestSigner CreateRsa(string kid = "rsa-key-1")
        => new(kid, RSA.Create(2048), null);

    public static JwtTestSigner CreateEcP256(string kid = "ec-key-1")
        => new(kid, null, ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public string BuildJwksJson()
    {
        ArrayBufferWriter<byte> buffer = new(1024);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("keys");
            writer.WriteStartObject();
            writer.WriteString("kid", this.Kid);
            writer.WriteString("use", "sig");

            if (_rsa is not null)
            {
                RSAParameters parameters = _rsa.ExportParameters(includePrivateParameters: false);
                writer.WriteString("kty", "RSA");
                writer.WriteString("alg", "RS256");
                writer.WriteString("n", Base64Url.EncodeToString(parameters.Modulus!));
                writer.WriteString("e", Base64Url.EncodeToString(parameters.Exponent!));
            }
            else if (_ecdsa is not null)
            {
                ECParameters parameters = _ecdsa.ExportParameters(includePrivateParameters: false);
                writer.WriteString("kty", "EC");
                writer.WriteString("alg", "ES256");
                writer.WriteString("crv", "P-256");
                writer.WriteString("x", Base64Url.EncodeToString(parameters.Q.X!));
                writer.WriteString("y", Base64Url.EncodeToString(parameters.Q.Y!));
            }

            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public string SignJwt(Action<Utf8JsonWriter> writeClaims, string? overrideAlg = null, string? overrideKid = null)
    {
        ArrayBufferWriter<byte> headerBuffer = new(128);
        using (Utf8JsonWriter headerWriter = new(headerBuffer))
        {
            headerWriter.WriteStartObject();
            headerWriter.WriteString("alg", overrideAlg ?? this.Algorithm);
            headerWriter.WriteString("typ", "JWT");
            headerWriter.WriteString("kid", overrideKid ?? this.Kid);
            headerWriter.WriteEndObject();
        }

        ArrayBufferWriter<byte> payloadBuffer = new(512);
        using (Utf8JsonWriter payloadWriter = new(payloadBuffer))
        {
            payloadWriter.WriteStartObject();
            writeClaims(payloadWriter);
            payloadWriter.WriteEndObject();
        }

        string headerPart = Base64Url.EncodeToString(headerBuffer.WrittenSpan);
        string payloadPart = Base64Url.EncodeToString(payloadBuffer.WrittenSpan);
        string signingInput = $"{headerPart}.{payloadPart}";
        byte[] signingBytes = Encoding.ASCII.GetBytes(signingInput);

        byte[] signature = _rsa is not null
            ? _rsa.SignData(signingBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : _ecdsa!.SignData(signingBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        string signaturePart = Base64Url.EncodeToString(signature);
        return $"{signingInput}.{signaturePart}";
    }

    public void Dispose()
    {
        _rsa?.Dispose();
        _ecdsa?.Dispose();
    }
}
