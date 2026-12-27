// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.InMemory;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Authentication;

/// <summary>Chooses the in-memory store for authentication challenges and sessions.</summary>
[PublicAPI]
public static class SetupAuthenticationInMemory
{
    extension(HeadlessAuthenticationSetupBuilder setup)
    {
        /// <summary>Stores challenges and sessions in process memory with default bounds. Intended for development and tests.</summary>
        public HeadlessAuthenticationSetupBuilder UseInMemory()
        {
            return setup.UseInMemory(static _ => { });
        }

        /// <summary>Stores challenges and sessions in process memory, binding <see cref="InMemoryAuthenticationOptions"/> from <paramref name="configuration"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UseInMemory(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterStorageExtension(new InMemoryStorageOptionsExtension(configuration));
            return setup;
        }

        /// <summary>Stores challenges and sessions in process memory, configured by <paramref name="configure"/>.</summary>
        public HeadlessAuthenticationSetupBuilder UseInMemory(Action<InMemoryAuthenticationOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterStorageExtension(new InMemoryStorageOptionsExtension(configure));
            return setup;
        }

        /// <summary>Stores challenges and sessions in process memory, configured by <paramref name="configure"/> with service access.</summary>
        public HeadlessAuthenticationSetupBuilder UseInMemory(
            Action<InMemoryAuthenticationOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterStorageExtension(new InMemoryStorageOptionsExtension(configure));
            return setup;
        }
    }

    private sealed class InMemoryStorageOptionsExtension : IAuthenticationProviderOptionsExtension
    {
        private readonly IConfiguration? _configuration;
        private readonly Action<InMemoryAuthenticationOptions>? _configure;
        private readonly Action<InMemoryAuthenticationOptions, IServiceProvider>? _configureWithServices;

        public InMemoryStorageOptionsExtension(IConfiguration configuration) => _configuration = configuration;

        public InMemoryStorageOptionsExtension(Action<InMemoryAuthenticationOptions> configure) =>
            _configure = configure;

        public InMemoryStorageOptionsExtension(Action<InMemoryAuthenticationOptions, IServiceProvider> configure) =>
            _configureWithServices = configure;

        public void AddServices(IServiceCollection services)
        {
            if (_configuration is not null)
            {
                services.Configure<InMemoryAuthenticationOptions, InMemoryAuthenticationOptionsValidator>(
                    _configuration
                );
            }
            else if (_configure is not null)
            {
                services.Configure<InMemoryAuthenticationOptions, InMemoryAuthenticationOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<InMemoryAuthenticationOptions, InMemoryAuthenticationOptionsValidator>(
                    _configureWithServices
                );
            }

            services.AddDevelopmentOnlyRule(
                DevelopmentOnlyRules.AuthenticationInMemory,
                "In-memory authentication storage loses every challenge, session, and TOTP authenticator on restart, and each replica sees only its own. Use a database authentication storage provider instead."
            );
            services.TryAddSingleton<IChallengeStore, InMemoryChallengeStore>();
            services.TryAddSingleton<ISessionStore, InMemorySessionStore>();
            services.TryAddSingleton<ITotpStore, InMemoryTotpStore>();
        }
    }
}
