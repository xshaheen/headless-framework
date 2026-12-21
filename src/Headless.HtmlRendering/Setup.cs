// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.HtmlRendering.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.HtmlRendering;

/// <summary>Registers Headless HTML rendering services with the dependency injection container.</summary>
[PublicAPI]
public static class SetupHtmlRendering
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <see cref="IHtmlRenderer"/> with default <see cref="HtmlRenderingOptions"/>.
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddHeadlessHtmlRendering()
        {
            services.AddOptions<HtmlRenderingOptions, HtmlRenderingOptionsValidator>();

            return services._AddHtmlRenderingCore();
        }

        /// <summary>
        /// Registers <see cref="IHtmlRenderer"/> and binds <see cref="HtmlRenderingOptions"/> from
        /// <paramref name="configuration"/>. Options are validated at host startup.
        /// </summary>
        /// <param name="configuration">The configuration section that binds <see cref="HtmlRenderingOptions"/>.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessHtmlRendering(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            services.Configure<HtmlRenderingOptions, HtmlRenderingOptionsValidator>(configuration);

            return services._AddHtmlRenderingCore();
        }

        /// <summary>
        /// Registers <see cref="IHtmlRenderer"/> and configures <see cref="HtmlRenderingOptions"/> with a delegate.
        /// Options are validated at host startup.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="HtmlRenderingOptions"/>.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessHtmlRendering(Action<HtmlRenderingOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            services.Configure<HtmlRenderingOptions, HtmlRenderingOptionsValidator>(setupAction);

            return services._AddHtmlRenderingCore();
        }

        /// <summary>
        /// Registers <see cref="IHtmlRenderer"/> and configures <see cref="HtmlRenderingOptions"/> with a delegate that
        /// can resolve services. Options are validated at host startup.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="HtmlRenderingOptions"/> using resolved services.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessHtmlRendering(Action<HtmlRenderingOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            services.Configure<HtmlRenderingOptions, HtmlRenderingOptionsValidator>(setupAction);

            return services._AddHtmlRenderingCore();
        }

        private IServiceCollection _AddHtmlRenderingCore()
        {
            services.TryAddSingleton<IHtmlRenderer, RazorHtmlRenderer>();

            return services;
        }
    }
}
