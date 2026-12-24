// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Identity.Contracts;
using Nalix.Identity.Internal;
using Nalix.Identity.Tests.TestSupport;
using Nalix.Observability;
using Nalix.Observability.Contracts;
using Nalix.Runtime.Groups;
using NSubstitute;

namespace Nalix.Identity.Tests;

[Collection(TestCollections.IdentityConfiguration)]
public sealed class IdentityAccessHandlersTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task HandleAsync_WhenGoogleTokenAllowed_GrantsObserverAndSetsUserIdAndIdentity()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler http = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);

        IdentityOptions options = new()
        {
            GoogleClientId = "n12d-google",
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowEmail("admin@gmail.com", PermissionLevel.OBSERVER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "n12d-google");
            w.WriteString("email", "Admin@Gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        IConnection connection = CreateConnection();
        using IdentityAccess request = PacketBase<IdentityAccess>.Create();
        request.InitializeTokenRequest(IdentityProvider.GOOGLE, jwt);

        using IdentityAccess response = await handler.HandleAsync(CreateContext(request, connection));

        Assert.Equal(IdentityAccessStage.RESPONSE, response.Stage);
        Assert.Equal(ProtocolReason.NONE, response.Reason);
        Assert.Equal(PermissionLevel.OBSERVER, response.AccessLevel);
        Assert.Equal("admin@gmail.com", response.UriOrEmail);
        Assert.Equal(PermissionLevel.OBSERVER, connection.Level);
        Assert.Equal("admin@gmail.com", connection.UserId);
        Assert.True(connection.TryGetIdentity(out VerifiedIdentity? identity));
        Assert.Equal(IdentityProvider.GOOGLE, identity.Provider);
        Assert.Equal("admin@gmail.com", identity.Email);
    }

    [Fact]
    public async Task HandleAsync_WhenGitHubDeviceFlowCompletes_GrantsObserverWithoutLeakingSecrets()
    {
        int tokenPollCount = 0;
        using FakeHttpMessageHandler http = new((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == "https://github.com/login/device/code")
            {
                return FakeHttpMessageHandler.Json(
                    HttpStatusCode.OK,
                    """{"device_code":"secret-device-code","user_code":"WDJB-MJHT","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
            }

            if (url == "https://github.com/login/oauth/access_token")
            {
                tokenPollCount++;
                if (tokenPollCount == 1)
                {
                    return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"error":"authorization_pending"}""");
                }

                if (tokenPollCount == 2)
                {
                    return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"error":"slow_down"}""");
                }

                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"access_token":"gho_secret_token","token_type":"bearer","scope":"user:email"}""");
            }

            if (url == "https://api.github.com/user/emails")
            {
                return FakeHttpMessageHandler.Json(
                    HttpStatusCode.OK,
                    """[{"email":"unverified@evil.com","primary":true,"verified":false},{"email":"dev@company.vn","primary":false,"verified":true}]""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);
        IdentityOptions options = new()
        {
            GitHubClientId = "Iv1.publicclientid",
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowDomain("company.vn", PermissionLevel.OBSERVER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        IConnection connection = CreateConnection();

        using IdentityAccess startReq = PacketBase<IdentityAccess>.Create();
        startReq.InitializeDeviceStart(IdentityProvider.GITHUB);
        using IdentityAccess challenge = await handler.HandleAsync(CreateContext(startReq, connection));

        Assert.Equal(IdentityAccessStage.DEVICE_CHALLENGE, challenge.Stage);
        Assert.Equal("WDJB-MJHT", challenge.TokenOrCode);
        Assert.Equal("https://github.com/login/device", challenge.UriOrEmail);
        Assert.DoesNotContain("secret-device-code", challenge.TokenOrCode, StringComparison.Ordinal);

        // Premature poll before interval elapses must not hit GitHub.
        using IdentityAccess earlyPollReq = PacketBase<IdentityAccess>.Create();
        earlyPollReq.InitializeDevicePoll(IdentityProvider.GITHUB);
        using IdentityAccess earlyPending = await handler.HandleAsync(CreateContext(earlyPollReq, connection));
        Assert.Equal(IdentityAccessStage.DEVICE_PENDING, earlyPending.Stage);
        Assert.Equal(1, http.CallCount);

        // First real poll -> authorization_pending.
        time.Advance(TimeSpan.FromSeconds(5));
        using IdentityAccess poll1Req = PacketBase<IdentityAccess>.Create();
        poll1Req.InitializeDevicePoll(IdentityProvider.GITHUB);
        using IdentityAccess poll1Resp = await handler.HandleAsync(CreateContext(poll1Req, connection));
        Assert.Equal(IdentityAccessStage.DEVICE_PENDING, poll1Resp.Stage);
        Assert.Equal((ushort)5, poll1Resp.IntervalSeconds);

        // Second real poll -> slow_down bumps interval by +5s to 10s.
        time.Advance(TimeSpan.FromSeconds(5));
        using IdentityAccess poll2Req = PacketBase<IdentityAccess>.Create();
        poll2Req.InitializeDevicePoll(IdentityProvider.GITHUB);
        using IdentityAccess poll2Resp = await handler.HandleAsync(CreateContext(poll2Req, connection));
        Assert.Equal(IdentityAccessStage.DEVICE_PENDING, poll2Resp.Stage);
        Assert.Equal((ushort)10, poll2Resp.IntervalSeconds);

        // Third real poll after 10s -> approved and matched against verified secondary email.
        time.Advance(TimeSpan.FromSeconds(10));
        using IdentityAccess poll3Req = PacketBase<IdentityAccess>.Create();
        poll3Req.InitializeDevicePoll(IdentityProvider.GITHUB);
        using IdentityAccess finalResp = await handler.HandleAsync(CreateContext(poll3Req, connection));

        Assert.Equal(IdentityAccessStage.RESPONSE, finalResp.Stage);
        Assert.Equal(ProtocolReason.NONE, finalResp.Reason);
        Assert.Equal(PermissionLevel.OBSERVER, finalResp.AccessLevel);
        Assert.Equal("dev@company.vn", finalResp.UriOrEmail);
        Assert.Equal(PermissionLevel.OBSERVER, connection.Level);
        Assert.Equal("dev@company.vn", connection.UserId);
    }

    [Fact]
    public async Task HandleAsync_WhenEmailNotAllowed_ReturnsForbiddenAndRateLimitsAfterMaxFailures()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler http = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);

        IdentityOptions options = new()
        {
            GoogleClientId = "n12d-google",
            MaxFailedAttempts = 5,
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowEmail("owner@gmail.com", PermissionLevel.OBSERVER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        IConnection connection = CreateConnection();

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "n12d-google");
            w.WriteString("email", "stranger@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        for (int i = 0; i < 5; i++)
        {
            using IdentityAccess badReq = PacketBase<IdentityAccess>.Create();
            badReq.InitializeTokenRequest(IdentityProvider.GOOGLE, jwt);
            using IdentityAccess badResp = await handler.HandleAsync(CreateContext(badReq, connection));
            Assert.Equal(ProtocolReason.FORBIDDEN, badResp.Reason);
        }

        using IdentityAccess blockedReq = PacketBase<IdentityAccess>.Create();
        blockedReq.InitializeTokenRequest(IdentityProvider.GOOGLE, jwt);
        using IdentityAccess blockedResp = await handler.HandleAsync(CreateContext(blockedReq, connection));
        Assert.Equal(ProtocolReason.RATE_LIMITED, blockedResp.Reason);
        Assert.Equal(PermissionLevel.ESTABLISHED, connection.Level);
    }

    [Fact]
    public async Task HandleAsync_WhenFallbackLevelConfigured_GrantsFallbackToUnlistedAndExplicitToBound()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler http = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);

        IdentityOptions options = new()
        {
            GoogleClientId = "n12d-google",
            FallbackLevel = PermissionLevel.USER,
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowEmail("owner@gmail.com", PermissionLevel.OWNER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        long nowUnix = s_now.ToUnixTimeSeconds();

        IConnection strangerConn = CreateConnection();
        string strangerJwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "n12d-google");
            w.WriteString("email", "player@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });
        using IdentityAccess strangerReq = PacketBase<IdentityAccess>.Create();
        strangerReq.InitializeTokenRequest(IdentityProvider.GOOGLE, strangerJwt);
        using IdentityAccess strangerResp = await handler.HandleAsync(CreateContext(strangerReq, strangerConn));

        Assert.Equal(ProtocolReason.NONE, strangerResp.Reason);
        Assert.Equal(PermissionLevel.USER, strangerConn.Level);

        IConnection ownerConn = CreateConnection();
        string ownerJwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "n12d-google");
            w.WriteString("email", "owner@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });
        using IdentityAccess ownerReq = PacketBase<IdentityAccess>.Create();
        ownerReq.InitializeTokenRequest(IdentityProvider.GOOGLE, ownerJwt);
        using IdentityAccess ownerResp = await handler.HandleAsync(CreateContext(ownerReq, ownerConn));

        Assert.Equal(ProtocolReason.NONE, ownerResp.Reason);
        Assert.Equal(PermissionLevel.OWNER, ownerConn.Level);
    }

    [Fact]
    public async Task HandleAsync_WhenProviderDisabled_ReturnsOperationUnsupported()
    {
        IdentityOptions options = new();
        _ = options.AllowEmail("admin@gmail.com", PermissionLevel.OBSERVER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        IConnection connection = CreateConnection();

        using IdentityAccess request = PacketBase<IdentityAccess>.Create();
        request.InitializeTokenRequest(IdentityProvider.GOOGLE, "a.b.c");
        using IdentityAccess response = await handler.HandleAsync(CreateContext(request, connection));

        Assert.Equal(ProtocolReason.OPERATION_UNSUPPORTED, response.Reason);
    }

    [Fact]
    public async Task HandleAsync_WhenGrantedObserver_SatisfiesObservabilityExactMatch()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("ms-1");
        using FakeHttpMessageHandler http = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);

        IdentityOptions options = new()
        {
            MicrosoftClientId = "n12d-ms",
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowEmail("ops@company.com", PermissionLevel.OBSERVER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        IConnection connection = CreateConnection();

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://login.microsoftonline.com/22222222-2222-2222-2222-222222222222/v2.0");
            w.WriteString("aud", "n12d-ms");
            w.WriteString("email", "ops@company.com");
            w.WriteBoolean("xms_edov", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        using IdentityAccess authReq = PacketBase<IdentityAccess>.Create();
        authReq.InitializeTokenRequest(IdentityProvider.MICROSOFT, jwt);
        using IdentityAccess authResp = await handler.HandleAsync(CreateContext(authReq, connection));
        Assert.Equal(ProtocolReason.NONE, authResp.Reason);
        Assert.Equal(PermissionLevel.OBSERVER, connection.Level);

        using RuntimeObservation obsReq = PacketBase<RuntimeObservation>.Create();
        obsReq.Initialize(RuntimeObservationStage.REQUEST, RuntimeObservationTargets.PROCESS);
        IPacketContext<RuntimeObservation> obsCtx = Substitute.For<IPacketContext<RuntimeObservation>>();
        obsCtx.Packet.Returns(obsReq);
        obsCtx.Connection.Returns(connection);

        await foreach (RuntimeObservation chunk in RuntimeObservationHandlers.HandleAsync(obsCtx))
        {
            using (chunk)
            {
                Assert.Equal(RuntimeObservationStage.RESPONSE, chunk.Stage);
                Assert.Equal(ProtocolReason.NONE, chunk.Reason);
            }
        }
    }

    [Fact]
    public async Task HandleAsync_WhenAppleAndCustomOidcAllowed_GrantObserverWithExpectedProviders()
    {
        using JwtTestSigner appleSigner = JwtTestSigner.CreateEcP256("apple-1");
        using JwtTestSigner customSigner = JwtTestSigner.CreateRsa("kc-1");
        using FakeHttpMessageHandler http = new((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == "https://appleid.apple.com/auth/keys")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, appleSigner.BuildJwksJson());
            }

            if (url == "https://sso.company.vn/realms/ops/certs")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, customSigner.BuildJwksJson());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);
        IdentityOptions options = new()
        {
            AppleClientId = "com.example.nalix",
            CustomOidcIssuer = "https://sso.company.vn/realms/ops",
            CustomOidcJwksUri = "https://sso.company.vn/realms/ops/certs",
            CustomOidcClientId = "nalix-dashboard",
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowEmail("apple@icloud.com", PermissionLevel.OBSERVER);
        _ = options.AllowDomain("company.vn", PermissionLevel.OBSERVER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        long nowUnix = s_now.ToUnixTimeSeconds();

        IConnection appleConn = CreateConnection();
        string appleJwt = appleSigner.SignJwt(w =>
        {
            w.WriteString("iss", "https://appleid.apple.com");
            w.WriteString("aud", "com.example.nalix");
            w.WriteString("email", "apple@icloud.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });
        using IdentityAccess appleReq = PacketBase<IdentityAccess>.Create();
        appleReq.InitializeTokenRequest(IdentityProvider.APPLE, appleJwt);
        using IdentityAccess appleResp = await handler.HandleAsync(CreateContext(appleReq, appleConn));

        Assert.Equal(ProtocolReason.NONE, appleResp.Reason);
        Assert.Equal(PermissionLevel.OBSERVER, appleConn.Level);
        Assert.True(appleConn.TryGetIdentity(out VerifiedIdentity? applePrincipal));
        Assert.Equal(IdentityProvider.APPLE, applePrincipal.Provider);

        IConnection customConn = CreateConnection();
        string customJwt = customSigner.SignJwt(w =>
        {
            w.WriteString("iss", "https://sso.company.vn/realms/ops");
            w.WriteString("aud", "nalix-dashboard");
            w.WriteString("email", "ops@company.vn");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });
        using IdentityAccess customReq = PacketBase<IdentityAccess>.Create();
        customReq.InitializeTokenRequest(IdentityProvider.CUSTOM_OIDC, customJwt);
        using IdentityAccess customResp = await handler.HandleAsync(CreateContext(customReq, customConn));

        Assert.Equal(ProtocolReason.NONE, customResp.Reason);
        Assert.Equal(PermissionLevel.OBSERVER, customConn.Level);
        Assert.True(customConn.TryGetIdentity(out VerifiedIdentity? customPrincipal));
        Assert.Equal(IdentityProvider.CUSTOM_OIDC, customPrincipal.Provider);
    }

    [Fact]
    public async Task HandleAsync_WhenGitHubDeviceFlowErrorsOrTimesOut_ReturnsExpectedReasons()
    {
        string tokenResponseJson = """{"error":"access_denied"}""";
        using FakeHttpMessageHandler http = new((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == "https://github.com/login/device/code")
            {
                return FakeHttpMessageHandler.Json(
                    HttpStatusCode.OK,
                    """{"device_code":"dc-1","user_code":"AAAA-BBBB","verification_uri":"https://github.com/login/device","expires_in":30,"interval":5}""");
            }

            if (url == "https://github.com/login/oauth/access_token")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, tokenResponseJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);
        IdentityOptions options = new()
        {
            GitHubClientId = "Iv1.public",
            DeviceFlowTimeout = TimeSpan.FromSeconds(30),
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowEmail("dev@company.vn", PermissionLevel.OBSERVER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        IConnection connection = CreateConnection();

        // Poll before DEVICE_START -> STATE_VIOLATION.
        using IdentityAccess prematurePoll = PacketBase<IdentityAccess>.Create();
        prematurePoll.InitializeDevicePoll(IdentityProvider.GITHUB);
        Assert.Equal(ProtocolReason.STATE_VIOLATION, (await handler.HandleAsync(CreateContext(prematurePoll, connection))).Reason);

        // Start + access_denied -> UNAUTHORIZED.
        using IdentityAccess start1 = PacketBase<IdentityAccess>.Create();
        start1.InitializeDeviceStart(IdentityProvider.GITHUB);
        _ = await handler.HandleAsync(CreateContext(start1, connection));
        time.Advance(TimeSpan.FromSeconds(5));
        using IdentityAccess pollDenied = PacketBase<IdentityAccess>.Create();
        pollDenied.InitializeDevicePoll(IdentityProvider.GITHUB);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, (await handler.HandleAsync(CreateContext(pollDenied, connection))).Reason);

        // Start + expired_token from GitHub -> TOKEN_EXPIRED.
        tokenResponseJson = """{"error":"expired_token"}""";
        using IdentityAccess start2 = PacketBase<IdentityAccess>.Create();
        start2.InitializeDeviceStart(IdentityProvider.GITHUB);
        _ = await handler.HandleAsync(CreateContext(start2, connection));
        time.Advance(TimeSpan.FromSeconds(5));
        using IdentityAccess pollExpired = PacketBase<IdentityAccess>.Create();
        pollExpired.InitializeDevicePoll(IdentityProvider.GITHUB);
        Assert.Equal(ProtocolReason.TOKEN_EXPIRED, (await handler.HandleAsync(CreateContext(pollExpired, connection))).Reason);

        // Start + local DeviceFlowTimeout expiry -> TOKEN_EXPIRED without calling GitHub.
        using IdentityAccess start3 = PacketBase<IdentityAccess>.Create();
        start3.InitializeDeviceStart(IdentityProvider.GITHUB);
        _ = await handler.HandleAsync(CreateContext(start3, connection));
        time.Advance(TimeSpan.FromSeconds(60));
        using IdentityAccess pollLocalTimeout = PacketBase<IdentityAccess>.Create();
        pollLocalTimeout.InitializeDevicePoll(IdentityProvider.GITHUB);
        Assert.Equal(ProtocolReason.TOKEN_EXPIRED, (await handler.HandleAsync(CreateContext(pollLocalTimeout, connection))).Reason);

        // Exhaust MaxStartsPerConnection (5) -> 6th returns RATE_LIMITED.
        for (int i = 3; i < 5; i++)
        {
            using IdentityAccess extraStart = PacketBase<IdentityAccess>.Create();
            extraStart.InitializeDeviceStart(IdentityProvider.GITHUB);
            Assert.Equal(IdentityAccessStage.DEVICE_CHALLENGE, (await handler.HandleAsync(CreateContext(extraStart, connection))).Stage);
        }

        using IdentityAccess cappedStart = PacketBase<IdentityAccess>.Create();
        cappedStart.InitializeDeviceStart(IdentityProvider.GITHUB);
        Assert.Equal(ProtocolReason.RATE_LIMITED, (await handler.HandleAsync(CreateContext(cappedStart, connection))).Reason);
    }

    [Fact]
    public void HandleAsync_WhenInspected_DeclaresEstablishedPermissionAndEncryption()
    {
        System.Reflection.MethodInfo? method = typeof(IdentityAccessHandlers)
            .GetMethod(nameof(IdentityAccessHandlers.HandleAsync));
        Assert.NotNull(method);

        PacketPermissionAttribute? permAttr = method
            .GetCustomAttributes(typeof(PacketPermissionAttribute), inherit: false)
            .OfType<PacketPermissionAttribute>()
            .SingleOrDefault();
        PacketEncryptionAttribute? encAttr = method
            .GetCustomAttributes(typeof(PacketEncryptionAttribute), inherit: false)
            .OfType<PacketEncryptionAttribute>()
            .SingleOrDefault();

        Assert.NotNull(permAttr);
        Assert.Equal(PermissionLevel.ESTABLISHED, permAttr.Level);
        Assert.NotNull(encAttr);
        Assert.True(encAttr.IsEncrypted);
    }

    [Fact]
    public async Task HandleAsync_WhenCustomResolverAndGroupRegistryActive_GrantsResolvedLevelOverridesUserIdAndMapsGroup()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler http = new((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == "https://github.com/login/device/code")
            {
                return FakeHttpMessageHandler.Json(
                    HttpStatusCode.OK,
                    """{"device_code":"dc-custom","user_code":"CUST-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
            }

            if (url == "https://github.com/login/oauth/access_token")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"access_token":"gho_custom","token_type":"bearer","scope":"user:email"}""");
            }

            if (url == "https://api.github.com/user/emails")
            {
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, """[{"email":"GH-User@Example.COM","primary":true,"verified":true}]""");
            }

            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson());
        });
        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);

        FakeAccessResolver resolver = new(
            (principal, configuredLevel) => IdentityAccessDecision.Allow(
                PermissionLevel.SUPERVISOR,
                principal.Provider == IdentityProvider.GOOGLE ? $"acct:{principal.Subject}" : $"gh:{principal.Email}"));
        InMemoryGroupStore groupStore = new();

        InstanceManager.Instance.Register<IIdentityAccessResolver>(resolver);
        InstanceManager.Instance.Register<IConnectionGroupRegistry>(groupStore);

        try
        {
            // Empty AccessBindings + FallbackLevel=NONE must still delegate when IIdentityAccessResolver is registered.
            IdentityOptions options = new()
            {
                GoogleClientId = "n12d-google",
                GitHubClientId = "Iv1.public",
                HttpClient = httpClient,
                TimeProvider = time
            };

            using IdentityAuthenticator authenticator = new(options);
            IdentityAccessHandlers handler = new(authenticator);
            long nowUnix = s_now.ToUnixTimeSeconds();

            IConnection oidcConn = CreateConnection();
            string jwt = signer.SignJwt(w =>
            {
                w.WriteString("iss", "https://accounts.google.com");
                w.WriteString("aud", "n12d-google");
                w.WriteString("sub", "google-sub-999");
                w.WriteString("email", "Admin@Gmail.com");
                w.WriteBoolean("email_verified", true);
                w.WriteNumber("iat", nowUnix);
                w.WriteNumber("exp", nowUnix + 300);
            });

            using IdentityAccess oidcReq = PacketBase<IdentityAccess>.Create();
            oidcReq.InitializeTokenRequest(IdentityProvider.GOOGLE, jwt);
            using IdentityAccess oidcResp = await handler.HandleAsync(CreateContext(oidcReq, oidcConn));

            Assert.Equal(ProtocolReason.NONE, oidcResp.Reason);
            Assert.Equal(PermissionLevel.SUPERVISOR, oidcConn.Level);
            Assert.Equal("acct:google-sub-999", oidcConn.UserId);
            Assert.True(oidcConn.TryGetIdentity(out VerifiedIdentity? oidcPrincipal));
            Assert.Equal("google-sub-999", oidcPrincipal.Subject);
            Assert.Equal(PermissionLevel.NONE, resolver.LastConfiguredLevel);
            Assert.Single(groupStore.GetGroupMembers("__user_:acct:google-sub-999"));

            IConnection ghConn = CreateConnection();
            using IdentityAccess startReq = PacketBase<IdentityAccess>.Create();
            startReq.InitializeDeviceStart(IdentityProvider.GITHUB);
            using IdentityAccess challenge = await handler.HandleAsync(CreateContext(startReq, ghConn));
            Assert.Equal(IdentityAccessStage.DEVICE_CHALLENGE, challenge.Stage);

            time.Advance(TimeSpan.FromSeconds(5));
            using IdentityAccess pollReq = PacketBase<IdentityAccess>.Create();
            pollReq.InitializeDevicePoll(IdentityProvider.GITHUB);
            using IdentityAccess ghResp = await handler.HandleAsync(CreateContext(pollReq, ghConn));

            Assert.Equal(ProtocolReason.NONE, ghResp.Reason);
            Assert.Equal(PermissionLevel.SUPERVISOR, ghConn.Level);
            Assert.Equal("gh:gh-user@example.com", ghConn.UserId);
            Assert.Single(groupStore.GetGroupMembers("__user_:gh:gh-user@example.com"));
        }
        finally
        {
            _ = InstanceManager.Instance.RemoveInstance(typeof(IIdentityAccessResolver));
            _ = InstanceManager.Instance.RemoveInstance(typeof(IConnectionGroupRegistry));
        }
    }

    [Fact]
    public async Task HandleAsync_WhenCustomResolverDenies_ReturnsDecisionReasonAndCountsFailure()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler http = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(http);
        ManualTimeProvider time = new(s_now);

        FakeAccessResolver resolver = new((_, _) => IdentityAccessDecision.Deny(ProtocolReason.BANNED));
        IdentityOptions options = new()
        {
            GoogleClientId = "n12d-google",
            AccessResolver = resolver,
            HttpClient = httpClient,
            TimeProvider = time
        };
        _ = options.AllowEmail("admin@gmail.com", PermissionLevel.OWNER);

        using IdentityAuthenticator authenticator = new(options);
        IdentityAccessHandlers handler = new(authenticator);
        IConnection connection = CreateConnection();
        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "n12d-google");
            w.WriteString("sub", "sub-banned");
            w.WriteString("email", "admin@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        using IdentityAccess request = PacketBase<IdentityAccess>.Create();
        request.InitializeTokenRequest(IdentityProvider.GOOGLE, jwt);
        using IdentityAccess response = await handler.HandleAsync(CreateContext(request, connection));

        Assert.Equal(ProtocolReason.BANNED, response.Reason);
        Assert.Equal(PermissionLevel.OWNER, resolver.LastConfiguredLevel);
        Assert.Equal(PermissionLevel.ESTABLISHED, connection.Level);
        Assert.False(connection.TryGetIdentity(out _));
    }

    private sealed class FakeAccessResolver(
        Func<IdentityPrincipal, PermissionLevel, IdentityAccessDecision> evaluate) : IIdentityAccessResolver
    {
        private readonly Func<IdentityPrincipal, PermissionLevel, IdentityAccessDecision> _evaluate = evaluate;

        public PermissionLevel LastConfiguredLevel { get; private set; }

        public ValueTask<IdentityAccessDecision> ResolveAsync(
            IConnection connection,
            IdentityPrincipal principal,
            PermissionLevel configuredLevel,
            CancellationToken cancellationToken = default)
        {
            this.LastConfiguredLevel = configuredLevel;
            return new ValueTask<IdentityAccessDecision>(_evaluate(principal, configuredLevel));
        }
    }

    private static IConnection CreateConnection(PermissionLevel level = PermissionLevel.ESTABLISHED)
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.Level = level;
        connection.Attributes.Returns(new ObjectMap<AttributeKey, object>());
        return connection;
    }

    private static IPacketContext<IdentityAccess> CreateContext(IdentityAccess packet, IConnection connection)
    {
        IPacketContext<IdentityAccess> context = Substitute.For<IPacketContext<IdentityAccess>>();
        context.Packet.Returns(packet);
        context.Connection.Returns(connection);
        return context;
    }
}
