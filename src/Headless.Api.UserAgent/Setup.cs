// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>Registers the DeviceDetector.NET-backed <see cref="IUserAgentParser"/>.</summary>
/// <remarks>
/// Every overload also registers a background warm-up that loads the device database once the host has started. It
/// does not hold readiness, and it does nothing when the application replaces the parser.
/// </remarks>
[PublicAPI]
public static class SetupUserAgent
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the user-agent parser, binding <see cref="UserAgentParserOptions"/> from the
        /// <see cref="UserAgentParserOptions.SectionPath"/> (<c>Headless:Api:UserAgent</c>) configuration section when
        /// <see cref="IConfiguration"/> is registered, or using defaults.
        /// </summary>
        /// <returns>The same <see cref="IServiceCollection"/>.</returns>
        public IServiceCollection AddHeadlessUserAgentParser()
        {
            services.ConfigureOptionalSection<UserAgentParserOptions, UserAgentParserOptionsValidator>(
                UserAgentParserOptions.SectionPath
            );

            return services._AddUserAgentParserCore();
        }

        /// <summary>Registers the user-agent parser with options bound from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">The configuration section bound to <see cref="UserAgentParserOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/>.</returns>
        /// <exception cref="OptionsValidationException">Thrown at host startup when the options fail validation.</exception>
        public IServiceCollection AddHeadlessUserAgentParser(IConfiguration configuration)
        {
            services.Configure<UserAgentParserOptions, UserAgentParserOptionsValidator>(configuration);

            return services._AddUserAgentParserCore();
        }

        /// <summary>Registers the user-agent parser with options configured by <paramref name="setupAction"/>.</summary>
        /// <param name="setupAction">Configures <see cref="UserAgentParserOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/>.</returns>
        /// <exception cref="OptionsValidationException">Thrown at host startup when the options fail validation.</exception>
        public IServiceCollection AddHeadlessUserAgentParser(Action<UserAgentParserOptions> setupAction)
        {
            services.Configure<UserAgentParserOptions, UserAgentParserOptionsValidator>(setupAction);

            return services._AddUserAgentParserCore();
        }

        /// <summary>
        /// Registers the user-agent parser with options configured by <paramref name="setupAction"/>, which receives the
        /// application's <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="UserAgentParserOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/>.</returns>
        /// <exception cref="OptionsValidationException">Thrown at host startup when the options fail validation.</exception>
        public IServiceCollection AddHeadlessUserAgentParser(
            Action<UserAgentParserOptions, IServiceProvider> setupAction
        )
        {
            services.Configure<UserAgentParserOptions, UserAgentParserOptionsValidator>(setupAction);

            return services._AddUserAgentParserCore();
        }

        private IServiceCollection _AddUserAgentParserCore()
        {
            // Replaces the identify-nothing fallback AddHeadless registers, whichever of the two calls runs first.
            services.AddOrReplaceSingleton<IUserAgentParser, UserAgentParser>();
            services.AddWarmup<UserAgentParserWarmup>();

            return services;
        }
    }
}
