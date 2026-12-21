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
[PublicAPI]
public static class SetupAuthenticationIdentity
{
    extension(HeadlessAuthenticationSetupBuilder setup)
    {
        /// <summary>
        /// Registers password, replay-guarded TOTP, and .NET 10 passkey credential verifiers for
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
        /// Registers password, replay-guarded TOTP, and .NET 10 passkey credential verifiers for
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
        /// Registers keyed password, replay-guarded TOTP, and .NET 10 passkey credential verifiers for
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
        /// Registers keyed password, replay-guarded TOTP, and .NET 10 passkey credential verifiers for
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
                services.TryAddScoped<
                    ICredentialVerifier<PasswordCredential>,
                    IdentityPasswordCredentialVerifier<TUser>
                >();
                services.TryAddScoped<ICredentialVerifier<TotpCredential>, IdentityTotpCredentialVerifier<TUser>>();
                services.TryAddScoped<
                    ICredentialVerifier<PasskeyCredential>,
                    IdentityPasskeyCredentialVerifier<TUser>
                >();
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
                    optionsName: realm
                )
            );

            services.TryAddKeyedScoped<ICredentialVerifier<TotpCredential>>(realm, (sp, _) =>
                new IdentityTotpCredentialVerifier<TUser>(
                    sp.GetRequiredService<UserManager<TUser>>(),
                    sp.GetKeyedService<IIdentitySubjectMapper<TUser>>(realm)
                        ?? sp.GetRequiredService<IIdentitySubjectMapper<TUser>>(),
                    sp.GetRequiredService<ITotpReplayGuard>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IOptionsMonitor<IdentityVerifierOptions>>(),
                    optionsName: realm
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
    }
}
