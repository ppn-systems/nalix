// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Identity.Internal;

namespace Nalix.Identity;

/// <summary>
/// Provides extension methods to register external identity authentication on <see cref="INetworkApplicationBuilder"/>.
/// </summary>
public static class IdentityApplicationBuilderExtensions
{
    private static readonly ConditionalWeakTable<INetworkApplicationBuilder, Lazy<IdentityAuthenticator>> s_registrations = new();

    /// <summary>
    /// Registers the external identity authentication handler using <see cref="IdentityOptions"/>
    /// bound from Nalix's standard INI configuration (<c>[Identity]</c> section) and any <c>Configure&lt;IdentityOptions&gt;</c> delegates.
    /// Calling this method multiple times on the same builder is idempotent.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseIdentity(this INetworkApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (s_registrations.TryGetValue(builder, out _))
        {
            return builder;
        }

        // Defer reading ConfigurationManager until Build() so Configure<IdentityOptions>() works in any call order.
        Lazy<IdentityAuthenticator> lazyAuthenticator = new(static () =>
        {
            IdentityOptions options = ConfigurationManager.Instance.Get<IdentityOptions>();
            options.Validate();
            InstanceManager.Instance.Register(options);
            return new IdentityAuthenticator(options);
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        s_registrations.Add(builder, lazyAuthenticator);

        _ = builder.AddListener(() => new IdentityLifecycleListener(lazyAuthenticator));
        _ = builder.ConfigureDispatchOptions(dispatchOptions =>
            _ = dispatchOptions.WithHandler(() => new IdentityAccessHandlers(lazyAuthenticator.Value)));

        return builder;
    }

    /// <summary>
    /// Registers the external identity authentication handler with an inline <see cref="IdentityOptions"/> configuration callback.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configure">Configures OIDC/Device Flow client IDs and allowed email/domain rules.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseIdentity(this INetworkApplicationBuilder builder, Action<IdentityOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        return builder.Configure(configure).UseIdentity();
    }

    private sealed class IdentityLifecycleListener(Lazy<IdentityAuthenticator> lazyAuthenticator) : IListener
    {
        public void Activate(CancellationToken cancellationToken = default)
        {
        }

        public void Deactivate(CancellationToken cancellationToken = default)
        {
            if (lazyAuthenticator.IsValueCreated)
            {
                lazyAuthenticator.Value.Dispose();
            }
        }

        public string GenerateReport()
        {
            if (!lazyAuthenticator.IsValueCreated)
            {
                return "Identity: uninitialized";
            }

            IdentityAuthenticator authenticator = lazyAuthenticator.Value;
            return string.Format(
                CultureInfo.InvariantCulture,
                "Identity: emails={0}, domains={1}, fallback={2}, google={3}, microsoft={4}, github={5}, apple={6}, customOidc={7}",
                authenticator.Policy.EmailRuleCount,
                authenticator.Policy.DomainRuleCount,
                authenticator.Policy.FallbackLevel,
                authenticator.GoogleVerifier is not null,
                authenticator.MicrosoftVerifier is not null,
                authenticator.GitHubAuthenticator is not null,
                authenticator.AppleVerifier is not null,
                authenticator.CustomOidcVerifier is not null);
        }

        public void WriteReportData(Utf8JsonWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);

            writer.WriteStartObject();
            if (!lazyAuthenticator.IsValueCreated)
            {
                writer.WriteBoolean("initialized", false);
                writer.WriteEndObject();
                return;
            }

            IdentityAuthenticator authenticator = lazyAuthenticator.Value;
            writer.WriteBoolean("initialized", true);
            writer.WriteNumber("emailRules", authenticator.Policy.EmailRuleCount);
            writer.WriteNumber("domainRules", authenticator.Policy.DomainRuleCount);
            writer.WriteString("fallbackLevel", authenticator.Policy.FallbackLevel.ToString());
            writer.WriteBoolean("googleEnabled", authenticator.GoogleVerifier is not null);
            writer.WriteBoolean("microsoftEnabled", authenticator.MicrosoftVerifier is not null);
            writer.WriteBoolean("githubEnabled", authenticator.GitHubAuthenticator is not null);
            writer.WriteBoolean("appleEnabled", authenticator.AppleVerifier is not null);
            writer.WriteBoolean("customOidcEnabled", authenticator.CustomOidcVerifier is not null);
            writer.WriteEndObject();
        }

        public void Dispose()
        {
            if (lazyAuthenticator.IsValueCreated)
            {
                lazyAuthenticator.Value.Dispose();
            }
        }
    }
}
