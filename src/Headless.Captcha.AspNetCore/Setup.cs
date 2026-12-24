// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Captcha;

/// <summary>
/// Registers <see cref="CaptchaAspNetCoreOptions"/> for the CAPTCHA endpoint filters: <c>RequireCaptcha()</c> on a
/// Minimal API endpoint or route group, and <see cref="RequireCaptchaAttribute"/> on an MVC controller or action.
/// </summary>
/// <remarks>
/// The filters verify through the providers <c>AddHeadlessCaptcha</c> registers, so the host must call it too. Without
/// it, a protected request throws <see cref="InvalidOperationException"/> and never reaches the endpoint. The filters
/// need no middleware and no <c>MvcOptions</c> change; without this call they use the option defaults.
/// </remarks>
[PublicAPI]
public static class SetupCaptchaAspNetCore
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the CAPTCHA filter options bound from the <see cref="CaptchaAspNetCoreOptions.SectionPath"/>
        /// (<c>Headless:Captcha:AspNetCore</c>) configuration section when <see cref="IConfiguration"/> is registered,
        /// or using defaults.
        /// </summary>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        public IServiceCollection AddHeadlessCaptchaAspNetCore()
        {
            Argument.IsNotNull(services);

            services.ConfigureOptionalSection<CaptchaAspNetCoreOptions, CaptchaAspNetCoreOptionsValidator>(
                CaptchaAspNetCoreOptions.SectionPath
            );

            return services;
        }

        /// <summary>Registers the CAPTCHA filter options bound from <paramref name="configuration"/>.</summary>
        /// <param name="configuration">The configuration section to bind, such as <c>Headless:Captcha:AspNetCore</c>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        /// <exception cref="OptionsValidationException">The bound options are invalid; thrown at host start.</exception>
        public IServiceCollection AddHeadlessCaptchaAspNetCore(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            services.Configure<CaptchaAspNetCoreOptions, CaptchaAspNetCoreOptionsValidator>(configuration);

            return services;
        }

        /// <summary>Registers the CAPTCHA filter options configured by <paramref name="setupAction"/>.</summary>
        /// <param name="setupAction">Configures <see cref="CaptchaAspNetCoreOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        /// <exception cref="OptionsValidationException">The configured options are invalid; thrown at host start.</exception>
        public IServiceCollection AddHeadlessCaptchaAspNetCore(Action<CaptchaAspNetCoreOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            services.Configure<CaptchaAspNetCoreOptions, CaptchaAspNetCoreOptionsValidator>(setupAction);

            return services;
        }

        /// <summary>
        /// Registers the CAPTCHA filter options configured by <paramref name="setupAction"/>, which can resolve services.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="CaptchaAspNetCoreOptions"/> with the service provider.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        /// <exception cref="OptionsValidationException">The configured options are invalid; thrown at host start.</exception>
        public IServiceCollection AddHeadlessCaptchaAspNetCore(
            Action<CaptchaAspNetCoreOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            services.Configure<CaptchaAspNetCoreOptions, CaptchaAspNetCoreOptionsValidator>(setupAction);

            return services;
        }
    }
}
