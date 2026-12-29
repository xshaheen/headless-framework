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

            if (string.IsNullOrWhiteSpace(realm))
            {
                services.TryAddScoped<IIdentityUserLookup<TUser>, DefaultIdentityUserLookup<TUser>>();
                services.TryAddScoped<IIdentitySubjectMapper<TUser>, DefaultIdentitySubjectMapper<TUser>>();
                services.TryAddScoped<ICredentialVerifier<PasswordCredential>>(
                    static sp => new IdentityPasswordCredentialVerifier<TUser>(
                        sp.GetRequiredService<UserManager<TUser>>(),
                        sp.GetRequiredService<IIdentityUserLookup<TUser>>(),
                        sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                        sp.GetService<SignInManager<TUser>>(),
                        totpStore: _IsEncryptedTotpRegistered(sp) ? sp.GetService<ITotpStore>() : null
                    )
                );
                services.TryAddScoped<
                    ICredentialVerifier<PasskeyCredential>,
                    IdentityPasskeyCredentialVerifier<TUser>
                >();

                // Decide at resolve time whether AddTotp() registered the standalone encrypted verifiers so wrapping
                // works regardless of registration order, while preserving custom app-registered verifiers.
                _ReplaceIfDefaultVerifier<TotpCredential>(services, TotpCredentialVerifier.DefaultFactory, static sp =>
                    sp.GetService<TotpCredentialVerifier>() is { } encryptedTotp
                        ? new IdentityEncryptedTotpCredentialVerifier<TUser>(
                            encryptedTotp,
                            sp.GetRequiredService<UserManager<TUser>>(),
                            sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                            sp.GetRequiredService<TimeProvider>(),
                            sp.GetService<SignInManager<TUser>>()
                        )
                        : new IdentityTotpCredentialVerifier<TUser>(
                            sp.GetRequiredService<UserManager<TUser>>(),
                            sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                            sp.GetRequiredService<ITotpReplayGuard>(),
                            sp.GetRequiredService<TimeProvider>(),
                            sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                            sp.GetService<SignInManager<TUser>>()
                        )
                );

                _ReplaceIfDefaultVerifier<RecoveryCodeCredential>(
                    services,
                    RecoveryCodeCredentialVerifier.DefaultFactory,
                    static sp => new IdentityRecoveryCodeCredentialVerifier<TUser>(
                        _GetRequiredRecoveryCodeVerifier(sp),
                        sp.GetRequiredService<UserManager<TUser>>(),
                        sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetService<SignInManager<TUser>>()
                    )
                );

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
                    totpStore: _IsEncryptedTotpRegistered(sp) ? sp.GetService<ITotpStore>() : null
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

            services.TryAddKeyedScoped<ICredentialVerifier<RecoveryCodeCredential>>(realm, (sp, _) =>
                new IdentityRecoveryCodeCredentialVerifier<TUser>(
                    _GetRequiredRecoveryCodeVerifier(sp),
                    sp.GetRequiredService<UserManager<TUser>>(),
                    sp.GetKeyedService<IIdentitySubjectMapper<TUser>>(realm)
                        ?? sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetService<SignInManager<TUser>>()
                )
            );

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

        private static bool _IsEncryptedTotpRegistered(IServiceProvider sp) =>
            sp.GetService<IServiceProviderIsService>()?.IsService(typeof(TotpCredentialVerifier)) ?? true;

        private static RecoveryCodeCredentialVerifier _GetRequiredRecoveryCodeVerifier(IServiceProvider sp) =>
            sp.GetService<RecoveryCodeCredentialVerifier>()
            ?? throw new InvalidOperationException(
                "Recovery-code verification requires encrypted TOTP. Call AddTotp() inside AddHeadlessAuthentication(...) alongside AddIdentityVerifiers."
            );

        private static void _ReplaceIfDefaultVerifier<TCredential>(
            IServiceCollection services,
            Func<IServiceProvider, ICredentialVerifier<TCredential>> defaultFactory,
            Func<IServiceProvider, ICredentialVerifier<TCredential>> factory
        )
        {
            // Only replace the exact default factory delegate registered by AddTotp(). Every other registration
            // (custom verifiers registered by type, instance, or factory, or an earlier AddIdentityVerifiers<TUser>())
            // stays untouched.
            for (var i = services.Count - 1; i >= 0; i--)
            {
                var descriptor = services[i];

                if (descriptor.IsKeyedService || descriptor.ServiceType != typeof(ICredentialVerifier<TCredential>))
                {
                    continue;
                }

                if (ReferenceEquals(descriptor.ImplementationFactory, defaultFactory))
                {
                    services[i] = ServiceDescriptor.Scoped(factory);
                }

                return;
            }

            services.TryAddScoped(factory);
        }
    }
}
