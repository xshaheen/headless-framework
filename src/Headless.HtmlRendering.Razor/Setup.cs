// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.HtmlRendering.Internal;
using Headless.HtmlRendering.Razor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.HtmlRendering;

/// <summary>Registers the ASP.NET Core Razor <c>HtmlRenderer</c> provider on <see cref="HeadlessHtmlRenderingSetupBuilder"/>.</summary>
[PublicAPI]
public static class SetupRazorHtmlRendering
{
    extension(HeadlessHtmlRenderingSetupBuilder setup)
    {
        /// <summary>
        /// Selects the Razor <c>HtmlRenderer</c> provider with default <see cref="RazorHtmlRenderingOptions"/>.
        /// </summary>
        /// <returns>The same builder for chaining.</returns>
        public HeadlessHtmlRenderingSetupBuilder UseRazor()
        {
            setup.RegisterExtension(
                new RazorHtmlRenderingOptionsExtension(static services =>
                    services.AddOptions<RazorHtmlRenderingOptions, RazorHtmlRenderingOptionsValidator>()
                )
            );

            return setup;
        }

        /// <summary>
        /// Selects the Razor <c>HtmlRenderer</c> provider and binds <see cref="RazorHtmlRenderingOptions"/> from
        /// <paramref name="configuration"/>.
        /// </summary>
        /// <param name="configuration">The configuration section that binds <see cref="RazorHtmlRenderingOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessHtmlRenderingSetupBuilder UseRazor(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(
                new RazorHtmlRenderingOptionsExtension(services =>
                    services.Configure<RazorHtmlRenderingOptions, RazorHtmlRenderingOptionsValidator>(configuration)
                )
            );

            return setup;
        }

        /// <summary>
        /// Selects the Razor <c>HtmlRenderer</c> provider and configures <see cref="RazorHtmlRenderingOptions"/> with
        /// a delegate.
        /// </summary>
        /// <param name="configure">Configures <see cref="RazorHtmlRenderingOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessHtmlRenderingSetupBuilder UseRazor(Action<RazorHtmlRenderingOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(
                new RazorHtmlRenderingOptionsExtension(services =>
                    services.Configure<RazorHtmlRenderingOptions, RazorHtmlRenderingOptionsValidator>(configure)
                )
            );

            return setup;
        }

        /// <summary>
        /// Selects the Razor <c>HtmlRenderer</c> provider and configures <see cref="RazorHtmlRenderingOptions"/> with
        /// a delegate that can resolve services.
        /// </summary>
        /// <param name="configure">Configures <see cref="RazorHtmlRenderingOptions"/> using resolved services.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessHtmlRenderingSetupBuilder UseRazor(Action<RazorHtmlRenderingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(
                new RazorHtmlRenderingOptionsExtension(services =>
                    services.Configure<RazorHtmlRenderingOptions, RazorHtmlRenderingOptionsValidator>(configure)
                )
            );

            return setup;
        }
    }

    private sealed class RazorHtmlRenderingOptionsExtension(Action<IServiceCollection> configureOptions)
        : IHtmlRenderingProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            configureOptions(services);
            services.TryAddSingleton<IHtmlRenderer, RazorHtmlRenderer>();
        }
    }
}
