// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Security.Asymmetric;
using Nalix.Codec.Security.Hashing;
using Nalix.Runtime.Security;
using Xunit;

namespace Nalix.Runtime.Tests.Security;

public sealed class FileCertificateStoreTests : IDisposable
{
    private readonly string _tempDirectory;

    public FileCertificateStoreTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "NalixStoreTests_" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, true);
            }
        }
        catch
        {
            // Ignore clean up errors
        }
    }

    [Fact]
    public void SaveAndLoad_WithKeyPair_RoundTripsAndSetsSecureUnixPermissions()
    {
        FileCertificateStore store = new();
        string path = Path.Combine(_tempDirectory, "test_identity.key");

        Bytes32 privateKey = Bytes32.Parse("1111111111111111111111111111111111111111111111111111111111111111");
        Bytes32 publicKey = Bytes32.Parse("2222222222222222222222222222222222222222222222222222222222222222");

        store.Save(path, privateKey, publicKey);

        // Verify loaded private key matches
        Bytes32 loaded = store.Load(path);
        Assert.Equal(privateKey, loaded);

        // Verify public key file exists
        string publicPath = Path.Combine(_tempDirectory, "test_identity.public");
        Assert.True(File.Exists(publicPath));

        // On Unix, verify permissions are 0600 (UserRead | UserWrite)
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode privateMode = File.GetUnixFileMode(path);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, privateMode);
        }
        else
        {
            FileSecurity security = FileSystemAclExtensions.GetAccessControl(new FileInfo(path));
            Assert.True(security.AreAccessRulesProtected);

            SecurityIdentifier users = new(WellKnownSidType.BuiltinUsersSid, null);
            SecurityIdentifier world = new(WellKnownSidType.WorldSid, null);
            AuthorizationRuleCollection rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            Assert.True(rules.Count > 0);

            foreach (AuthorizationRule rule in rules)
            {
                FileSystemAccessRule fsRule = Assert.IsType<FileSystemAccessRule>(rule);
                Assert.NotEqual(users, fsRule.IdentityReference);
                Assert.NotEqual(world, fsRule.IdentityReference);
            }
        }
    }

    [Fact]
    public void Load_WhenKeyFileMissing_AutoGeneratesAndEmitsWarningWithFingerprint()
    {
        ConcurrentQueue<DiagnosticLog> warnings = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new WarningObserver(warnings));

        FileCertificateStore store = new();
        string path = Path.Combine(_tempDirectory, "missing_identity.private");

        Bytes32 loadedPrivateKey = store.Load(path);
        Bytes32 expectedPublicKey = X25519.GenerateKeyFromPrivateKey(loadedPrivateKey).PublicKey;
        Bytes32 expectedFingerprint = Keccak256.HashDataToFixed(expectedPublicKey.AsSpan());

        DiagnosticLog[] captured = [.. warnings];
        Assert.Single(captured);
        Assert.Contains("identity-auto-generated", captured[0].Message, StringComparison.Ordinal);
        Assert.Contains($"KECCAK256:{expectedFingerprint}", captured[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain(loadedPrivateKey.ToString(), captured[0].Message, StringComparison.OrdinalIgnoreCase);

        // Subsequent load of existing key should not emit an auto-generation warning.
        Bytes32 reloaded = store.Load(path);
        Assert.Equal(loadedPrivateKey, reloaded);
        Assert.Single(warnings);
    }

    [Fact]
    public void Load_WhenStalePublicFileExists_RewritesItWithTheGeneratedPublicKey()
    {
        FileCertificateStore store = new();
        string path = Path.Combine(_tempDirectory, "identity.key");
        string publicPath = Path.Combine(_tempDirectory, "identity.public");

        Bytes32 stalePublicKey = Bytes32.Parse("3333333333333333333333333333333333333333333333333333333333333333");
        File.WriteAllText(publicPath, stalePublicKey.ToString());

        Bytes32 loadedPrivateKey = store.Load(path);
        Bytes32 expectedPublicKey = X25519.GenerateKeyFromPrivateKey(loadedPrivateKey).PublicKey;

        Bytes32 writtenPublicKey = Bytes32.Parse(File.ReadAllText(publicPath).Trim());
        Assert.Equal(expectedPublicKey, writtenPublicKey);
    }

    [Fact]
    public void Load_WhenPathHasPublicExtension_KeepsTheGeneratedPrivateKey()
    {
        FileCertificateStore store = new();
        string path = Path.Combine(_tempDirectory, "identity.public");

        Bytes32 loadedPrivateKey = store.Load(path);
        Bytes32 reloaded = store.Load(path);

        Assert.Equal(loadedPrivateKey, reloaded);
        Assert.Equal(loadedPrivateKey, Bytes32.Parse(File.ReadAllText(path).Trim()));
    }

    private sealed class WarningObserver(ConcurrentQueue<DiagnosticLog> warnings) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (string.Equals(value.Key, DiagnosticsEvents.Internal.Warning, StringComparison.Ordinal) &&
                value.Value is DiagnosticLog log &&
                string.Equals(log.Tag, "RT.FileCertificateStore:Load", StringComparison.Ordinal))
            {
                warnings.Enqueue(log);
            }
        }
    }
}

