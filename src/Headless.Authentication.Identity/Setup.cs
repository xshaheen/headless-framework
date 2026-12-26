// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Identity;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>Registers ASP.NET Core Identity credential verifiers (password, TOTP, and passkey).</summary>
public static class SetupAuthenticationIdentity
{
    extension(HeadlessAuthenticationSetupBuilder setup)
    {
        /// <summary>
        /// Registers password, replay-guarded TOTP, and passkey credential verifiers for
        /// <typeparamref name="TUser"/>. Works with or without Headless sessions (OpenIddict-compatible).
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddIdentityVerifiers<TUser>(
            Action<IdentityVerifierOptions>? configure = null
        )
            where TUser : class
        {
            setup.RegisterFeatureExtension(new IdentityVerifiersExtension<TUser>(realm: null, configure: configure));
            return setup;
        }

        /// <summary>
        /// Registers password, replay-guarded TOTP, and passkey credential verifiers for
        /// <typeparamref name="TUser"/>, bound from <paramref name="configuration"/>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddIdentityVerifiers<TUser>(IConfiguration configuration)
            where TUser : class
        {
            Argument.IsNotNull(configuration);

            setup.RegisterFeatureExtension(
                new IdentityVerifiersExtension<TUser>(realm: null, configuration: configuration)
            );
            return setup;
        }

        /// <summary>
        /// Registers keyed password, replay-guarded TOTP, and passkey credential verifiers for
        /// <typeparamref name="TUser"/> under the named <paramref name="realm"/> so multi-user-type hosts can resolve
        /// distinct verifiers side by side via <c>[FromKeyedServices(realm)]</c>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddIdentityVerifiers<TUser>(
            string realm,
            Action<IdentityVerifierOptions>? configure = null
        )
            where TUser : class
        {
            Argument.IsNotNullOrWhiteSpace(realm);

            setup.RegisterFeatureExtension(new IdentityVerifiersExtension<TUser>(realm: realm, configure: configure));
            return setup;
        }

        /// <summary>
        /// Registers keyed password, replay-guarded TOTP, and passkey credential verifiers for
        /// <typeparamref name="TUser"/> under the named <paramref name="realm"/>, bound from
        /// <paramref name="configuration"/>.
        /// </summary>
        public HeadlessAuthenticationSetupBuilder AddIdentityVerifiers<TUser>(
            string realm,
            IConfiguration configuration
        )
            where TUser : class
        {
            Argument.IsNotNullOrWhiteSpace(realm);
            Argument.IsNotNull(configuration);

            setup.RegisterFeatureExtension(
                new IdentityVerifiersExtension<TUser>(realm: realm, configuration: configuration)
            );
            return setup;
        }
    }

    private sealed class IdentityVerifiersExtension<TUser>(
        string? realm,
        IConfiguration? configuration = null,
        Action<IdentityVerifierOptions>? configure = null
    ) : IAuthenticationProviderOptionsExtension
        where TUser : class
    {
        public void AddServices(IServiceCollection services)
        {
            var optionsName = string.IsNullOrWhiteSpace(realm) ? Options.DefaultName : realm;
            services.AddOptions<IdentityVerifierOptions, IdentityVerifierOptionsValidator>(optionsName);

            if (configuration is not null)
            {
                services.Configure<IdentityVerifierOptions, IdentityVerifierOptionsValidator>(
                    configuration,
                    name: optionsName
                );
            }
            else if (configure is not null)
            {
                services.Configure<IdentityVerifierOptions, IdentityVerifierOptionsValidator>(
                    configure,
                    name: optionsName
                );
            }

            services.TryAddSingleton<ITotpReplayGuard>(static sp =>
            {
                var challengeStore = sp.GetService<IChallengeStore>();

                return challengeStore is not null
                    ? new ChallengeStoreTotpReplayGuard(challengeStore)
                    : new InMemoryTotpReplayGuard(
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>()
                    );
            });

            var hasEncryptedTotp = _HasStandaloneVerifier<TotpCredentialVerifier>(services);

            if (string.IsNullOrWhiteSpace(realm))
            {
                services.TryAddScoped<IIdentityUserLookup<TUser>, DefaultIdentityUserLookup<TUser>>();
                services.TryAddScoped<IIdentitySubjectMapper<TUser>, DefaultIdentitySubjectMapper<TUser>>();
                services.TryAddScoped<ICredentialVerifier<PasswordCredential>>(
                    sp => new IdentityPasswordCredentialVerifier<TUser>(
                        sp.GetRequiredService<UserManager<TUser>>(),
                        sp.GetRequiredService<IIdentityUserLookup<TUser>>(),
                        sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                        sp.GetService<SignInManager<TUser>>(),
                        totpStore: hasEncryptedTotp ? sp.GetService<ITotpStore>() : null
                    )
                );
                services.TryAddScoped<
                    ICredentialVerifier<PasskeyCredential>,
                    IdentityPasskeyCredentialVerifier<TUser>
                >();

                // When AddTotp() registered the standalone encrypted verifiers, wrap them with Identity account
                // eligibility, lockout accounting, and subject mapping; preserve custom app-registered verifiers.
                if (hasEncryptedTotp)
                {
                    _ReplaceIfDefaultVerifier<TotpCredential>(
                        services,
                        static sp => new IdentityEncryptedTotpCredentialVerifier<TUser>(
                            sp.GetRequiredService<TotpCredentialVerifier>(),
                            sp.GetRequiredService<UserManager<TUser>>(),
                            sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                            sp.GetRequiredService<TimeProvider>(),
                            sp.GetService<SignInManager<TUser>>()
                        )
                    );
                }
                else
                {
                    services.TryAddScoped<ICredentialVerifier<TotpCredential>>(
                        static sp => new IdentityTotpCredentialVerifier<TUser>(
                            sp.GetRequiredService<UserManager<TUser>>(),
                            sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                            sp.GetRequiredService<ITotpReplayGuard>(),
                            sp.GetRequiredService<TimeProvider>(),
                            sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                            sp.GetService<SignInManager<TUser>>()
                        )
                    );
                }

                if (_HasStandaloneVerifier<RecoveryCodeCredentialVerifier>(services))
                {
                    _ReplaceIfDefaultVerifier<RecoveryCodeCredential>(
                        services,
                        static sp => new IdentityRecoveryCodeCredentialVerifier<TUser>(
                            sp.GetRequiredService<RecoveryCodeCredentialVerifier>(),
                            sp.GetRequiredService<UserManager<TUser>>(),
                            sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                            sp.GetRequiredService<TimeProvider>(),
                            sp.GetService<SignInManager<TUser>>()
                        )
                    );
                }

                return;
            }

            services.TryAddKeyedScoped<IIdentityUserLookup<TUser>>(realm, (sp, _) =>
                new DefaultIdentityUserLookup<TUser>(
                    sp.GetRequiredService<UserManager<TUser>>(),
                    sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                    optionsName: realm
                )
            );

            services.TryAddKeyedScoped<IIdentitySubjectMapper<TUser>>(realm, static (sp, _) =>
                new DefaultIdentitySubjectMapper<TUser>(sp.GetRequiredService<UserManager<TUser>>())
            );

            services.TryAddKeyedScoped<ICredentialVerifier<PasswordCredential>>(realm, (sp, _) =>
                new IdentityPasswordCredentialVerifier<TUser>(
                    sp.GetRequiredService<UserManager<TUser>>(),
                    sp.GetKeyedService<IIdentityUserLookup<TUser>>(realm)
                        ?? sp.GetRequiredService<IIdentityUserLookup<TUser>>(),
                    sp.GetKeyedService<IIdentitySubjectMapper<TUser>>(realm)
                        ?? sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                    sp.GetService<SignInManager<TUser>>(),
                    optionsName: realm,
                    totpStore: hasEncryptedTotp ? sp.GetService<ITotpStore>() : null
                )
            );

            services.TryAddKeyedScoped<ICredentialVerifier<TotpCredential>>(realm, (sp, _) =>
            {
                var subjectMapper = sp.GetKeyedService<IIdentitySubjectMapper<TUser>>(realm)
                    ?? sp.GetRequiredService<IIdentitySubjectMapper<TUser>>();

                return sp.GetService<TotpCredentialVerifier>() is { } encryptedTotp
                    ? new IdentityEncryptedTotpCredentialVerifier<TUser>(
                        encryptedTotp,
                        sp.GetRequiredService<UserManager<TUser>>(),
                        subjectMapper,
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetService<SignInManager<TUser>>()
                    )
                    : new IdentityTotpCredentialVerifier<TUser>(
                        sp.GetRequiredService<UserManager<TUser>>(),
                        subjectMapper,
                        sp.GetRequiredService<ITotpReplayGuard>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                        sp.GetService<SignInManager<TUser>>(),
                        optionsName: realm
                    );
            });

            if (_HasStandaloneVerifier<RecoveryCodeCredentialVerifier>(services))
            {
                services.TryAddKeyedScoped<ICredentialVerifier<RecoveryCodeCredential>>(realm, (sp, _) =>
                    new IdentityRecoveryCodeCredentialVerifier<TUser>(
                        sp.GetRequiredService<RecoveryCodeCredentialVerifier>(),
                        sp.GetRequiredService<UserManager<TUser>>(),
                        sp.GetKeyedService<IIdentitySubjectMapper<TUser>>(realm)
                            ?? sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetService<SignInManager<TUser>>()
                    )
                );
            }

            services.TryAddKeyedScoped<ICredentialVerifier<PasskeyCredential>>(realm, (sp, _) =>
                new IdentityPasskeyCredentialVerifier<TUser>(
                    sp.GetRequiredService<UserManager<TUser>>(),
                    sp.GetKeyedService<IIdentitySubjectMapper<TUser>>(realm)
                        ?? sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetService<IPasskeyHandler<TUser>>(),
                    sp.GetService<SignInManager<TUser>>(),
                    sp.GetService<IHttpContextAccessor>()
                )
            );
        }

        private static bool _HasStandaloneVerifier<TVerifier>(IServiceCollection services)
        {
            foreach (var descriptor in services)
            {
                if (!descriptor.IsKeyedService && descriptor.ServiceType == typeof(TVerifier))
                {
                    return true;
                }
            }

            return false;
        }

        private static void _ReplaceIfDefaultVerifier<TCredential>(
            IServiceCollection services,
            Func<IServiceProvider, ICredentialVerifier<TCredential>> factory
        )
        {
            // Only replace the default factory registered by AddTotp (ServiceType == ICredentialVerifier<T>,
            // ImplementationFactory != null, ImplementationType == null). A custom app verifier registered via
            // AddVerifier<TCredential, TCustom>() uses ImplementationType and is preserved untouched.
            for (var i = 0; i < services.Count; i++)
            {
                var descriptor = services[i];

                if (descriptor.IsKeyedService || descriptor.ServiceType != typeof(ICredentialVerifier<TCredential>))
                {
                    continue;
                }

                if (descriptor.ImplementationType is not null)
                {
                    return;
                }

                services[i] = ServiceDescriptor.Scoped(factory);
                return;
            }

            services.TryAddScoped(factory);
        }
    }
}
