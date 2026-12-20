// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Identity;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
            setup.RegisterFeatureExtension(new IdentityVerifiersExtension<TUser>(configure: configure));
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

            setup.RegisterFeatureExtension(new IdentityVerifiersExtension<TUser>(configuration: configuration));
            return setup;
        }
    }

    private sealed class IdentityVerifiersExtension<TUser>(
        IConfiguration? configuration = null,
        Action<IdentityVerifierOptions>? configure = null
    ) : IAuthenticationProviderOptionsExtension
        where TUser : class
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddOptions<IdentityVerifierOptions, IdentityVerifierOptionsValidator>();

            if (configuration is not null)
            {
                services.Configure<IdentityVerifierOptions, IdentityVerifierOptionsValidator>(configuration);
            }
            else if (configure is not null)
            {
                services.Configure(configure);
            }

            services.TryAddSingleton<ITotpReplayGuard, InMemoryTotpReplayGuard>();
            services.TryAddScoped<IIdentityUserLookup<TUser>, DefaultIdentityUserLookup<TUser>>();
            services.TryAddScoped<IIdentitySubjectMapper<TUser>, DefaultIdentitySubjectMapper<TUser>>();
            services.TryAddScoped<ICredentialVerifier<PasswordCredential>, IdentityPasswordCredentialVerifier<TUser>>();
            services.TryAddScoped<ICredentialVerifier<TotpCredential>, IdentityTotpCredentialVerifier<TUser>>();
            services.TryAddScoped<ICredentialVerifier<PasskeyCredential>, IdentityPasskeyCredentialVerifier<TUser>>();
        }
    }
}
