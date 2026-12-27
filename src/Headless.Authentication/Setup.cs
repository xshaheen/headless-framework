// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Encryption;
using Headless.Hosting;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>Registers Headless sign-in infrastructure with opt-in capabilities.</summary>
[PublicAPI]
public static class SetupAuthentication
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers Headless authentication services configured by <paramref name="configure"/>.
        /// Enable only the capabilities the host needs: e.g., challenges and verifiers alone for an OpenIddict host,
        /// or challenges, sessions, JWT issuance, flow policy, Identity verifiers, and ASP.NET Core integration for a
        /// self-issuing host.
        /// </summary>
        /// <param name="configure">Chooses the storage provider and capabilities to enable.</param>
        /// <returns>The service collection to support method chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// A storage-backed capability was enabled without a storage provider, or multiple storage providers were chosen.
        /// </exception>
        public IServiceCollection AddHeadlessAuthentication(Action<HeadlessAuthenticationSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessAuthenticationSetupBuilder(services);
            configure(setup);

            var needsStorage = setup.ChallengesEnabled || setup.SessionsEnabled || setup.TotpEnabled;

            if (needsStorage || setup.StorageExtensions.Count > 0)
            {
                services.GuardSingleStorageProvider(
                    setup.StorageExtensions.Count,
                    setup.StorageExtensions.Count == 1
                        ? setup.StorageExtensions[0].GetType().FullName ?? "unknown"
                        : "unknown",
                    "Headless.Authentication",
                    ["UseInMemory", "UsePostgreSql", "UseSqlServer"],
                    static name => new AuthenticationStorageRegistration(name)
                );
            }

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IGuidGenerator>(_ => new SequentialGuidGenerator(SequentialGuidType.Version7));

            if (setup.ChallengesEnabled)
            {
                services.AddOptions<ChallengeOptions, ChallengeOptionsValidator>();

                if (setup.ChallengeConfiguration is not null)
                {
                    services.Configure<ChallengeOptions, ChallengeOptionsValidator>(setup.ChallengeConfiguration);
                }

                if (setup.ChallengeConfigurator is not null)
                {
                    services.Configure(setup.ChallengeConfigurator);
                }

                services.TryAddSingleton<IChallengeService, ChallengeService>();
                services.TryAddSingleton<IUnitOfWorkChallenges, UnitOfWorkChallengesFeature>();
                services.AddUnitOfWork();
                services.TryAddScoped<ICredentialVerifier<OtpCredential>, OtpCredentialVerifier>();
                services.TryAddScoped<ICredentialVerifier<MagicLinkCredential>, MagicLinkCredentialVerifier>();
                services.TryAddScoped<IAuthenticationRetentionPurger, AuthenticationRetentionPurger>();
                services.AddRetentionTarget<ChallengeRetentionTarget>();
            }

            if (setup.JwtTokensEnabled)
            {
                if (
                    setup.JwtConfiguration is not null
                    || setup.JwtConfigurator is not null
                    || setup.JwtRealms.Count == 0
                )
                {
                    services.AddOptions<JwtTokenOptions, JwtTokenOptionsValidator>();

                    if (setup.JwtConfiguration is not null)
                    {
                        services.Configure<JwtTokenOptions, JwtTokenOptionsValidator>(setup.JwtConfiguration);
                    }

                    if (setup.JwtConfigurator is not null)
                    {
                        services.Configure(setup.JwtConfigurator);
                    }
                }

                foreach (var (realm, realmConfig, realmConfigure) in setup.JwtRealms)
                {
                    if (realmConfig is not null)
                    {
                        services.Configure<JwtTokenOptions, JwtTokenOptionsValidator>(realmConfig, name: realm);
                    }
                    else if (realmConfigure is not null)
                    {
                        services.Configure<JwtTokenOptions, JwtTokenOptionsValidator>(realmConfigure, name: realm);
                    }
                }

                services.TryAddSingleton<JwtSigningKeyRegistry>();
                services.TryAddScoped<IAccessTokenIssuer, JwtAccessTokenIssuer>();
                services.TryAddSingleton<IJwksProvider, DefaultJwksProvider>();
            }

            if (setup.SessionsEnabled)
            {
                services.AddOptions<SessionOptions, SessionOptionsValidator>();

                if (setup.SessionConfiguration is not null)
                {
                    services.Configure<SessionOptions, SessionOptionsValidator>(setup.SessionConfiguration);
                }

                if (setup.SessionConfigurator is not null)
                {
                    services.Configure(setup.SessionConfigurator);
                }

                services.TryAddScoped<ISessionManager, SessionManager>();
                // A factory, so a host with a scoped custom ISessionStore still starts and only its unit.Sessions calls
                // fail. The lifetime is checked here because the container refuses to capture a scoped store in this
                // singleton only while scope validation is on, which is off in production by default.
                services.TryAddSingleton<IUnitOfWorkSessions>(sp =>
                {
                    _RequireSingleton<ISessionStore>(services, "unit.Sessions", nameof(ISessionManager));

                    return new UnitOfWorkSessionsFeature(
                        sp.GetRequiredService<ISessionStore>(),
                        sp.GetRequiredService<IGuidGenerator>(),
                        sp.GetRequiredService<IOptionsMonitor<SessionOptions>>(),
                        sp.GetRequiredService<IServiceScopeFactory>(),
                        sp.GetRequiredService<ILogger<UnitOfWorkSessionsFeature>>()
                    );
                });
                services.AddUnitOfWork();
                services.TryAddScoped<IImpersonationManager, ImpersonationManager>();
                services.TryAddScoped<IAuthenticationRetentionPurger, AuthenticationRetentionPurger>();
                services.AddRetentionTarget<SessionRetentionTarget>();
            }

            if (setup.FlowPolicyEnabled || setup.SessionsEnabled)
            {
                services.AddOptions<SignInFlowPolicyOptions, SignInFlowPolicyOptionsValidator>();

                if (setup.FlowPolicyConfiguration is not null)
                {
                    services.Configure<SignInFlowPolicyOptions, SignInFlowPolicyOptionsValidator>(
                        setup.FlowPolicyConfiguration
                    );
                }

                if (setup.FlowPolicyConfigurator is not null)
                {
                    services.Configure(setup.FlowPolicyConfigurator);
                }

                services.TryAddScoped<IAuthenticationFlowEvaluator, AuthenticationFlowEvaluator>();
            }

            if (setup.TotpEnabled)
            {
                services.AddOptions<TotpOptions, TotpOptionsValidator>();

                if (setup.TotpConfiguration is not null)
                {
                    services.Configure<TotpOptions, TotpOptionsValidator>(setup.TotpConfiguration);
                }

                if (setup.TotpConfigurator is not null)
                {
                    services.Configure(setup.TotpConfigurator);
                }

                services.TryAddScoped<ITotpService, TotpService>();
                // A factory for the same reason as unit.Sessions above: a scoped custom store or encryptor fails only here.
                services.TryAddSingleton<IUnitOfWorkTotp>(sp =>
                {
                    _RequireSingleton<ITotpStore>(services, "unit.Totp", nameof(ITotpService));
                    _RequireSingleton<IFieldEncryptor>(services, "unit.Totp", nameof(ITotpService));

                    return new UnitOfWorkTotpFeature(
                        sp.GetRequiredService<ITotpStore>(),
                        sp.GetRequiredService<IFieldEncryptor>(),
                        sp.GetRequiredService<IGuidGenerator>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IOptionsMonitor<TotpOptions>>()
                    );
                });
                services.AddUnitOfWork();
                services.TryAddScoped<TotpCredentialVerifier>();
                services.TryAddScoped<RecoveryCodeCredentialVerifier>();
                services.TryAddScoped<ICredentialVerifier<TotpCredential>>(static sp =>
                    sp.GetRequiredService<TotpCredentialVerifier>()
                );
                services.TryAddScoped<ICredentialVerifier<RecoveryCodeCredential>>(static sp =>
                    sp.GetRequiredService<RecoveryCodeCredentialVerifier>()
                );
            }

            if (setup.StorageExtensions.Count == 1)
            {
                setup.StorageExtensions[0].AddServices(services);
            }

            foreach (var extension in setup.FeatureExtensions)
            {
                extension.AddServices(services);
            }

            return services;
        }
    }

    private static void _RequireSingleton<TService>(IServiceCollection services, string accessor, string alternative)
    {
        // The last unkeyed registration is the one the container resolves.
        var lifetime = services
            .LastOrDefault(static x => !x.IsKeyedService && x.ServiceType == typeof(TService))
            ?.Lifetime;

        if (lifetime is { } registered && registered != ServiceLifetime.Singleton)
        {
            throw new InvalidOperationException(
                $"{typeof(TService).Name} is registered as {registered}, but {accessor} is shared by every unit of "
                    + "work, so it needs a singleton. Register the service as a singleton, or call "
                    + $"{alternative}, which commits on its own."
            );
        }
    }

    private sealed record AuthenticationStorageRegistration(string Provider);
}
