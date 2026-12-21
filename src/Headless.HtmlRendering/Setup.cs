// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.HtmlRendering;

/// <summary>Registers Headless HTML rendering services with the dependency injection container.</summary>
[PublicAPI]
public static class SetupHtmlRendering
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <see cref="IHtmlRenderer"/> using the single provider selected in <paramref name="configure"/>
        /// (for example <c>setup.UseRazor()</c> from <c>Headless.HtmlRendering.Razor</c>). Contributions are queued
        /// until the setup gates pass, so a failed setup leaves <paramref name="services"/> unchanged.
        /// </summary>
        /// <param name="configure">A delegate that selects the HTML rendering provider.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// Zero or multiple providers were selected, or <c>AddHeadlessHtmlRendering</c> was already called on this
        /// <see cref="IServiceCollection"/>.
        /// </exception>
        public IServiceCollection AddHeadlessHtmlRendering(Action<HeadlessHtmlRenderingSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessHtmlRenderingSetupBuilder(services);
            configure(setup);

            return _AddHtmlRenderingCore(services, setup);
        }
    }

    private static IServiceCollection _AddHtmlRenderingCore(
        IServiceCollection services,
        HeadlessHtmlRenderingSetupBuilder setup
    )
    {
        if (setup.Extensions.Count != 1)
        {
            throw new InvalidOperationException(
                setup.Extensions.Count == 0
                    ? "Headless.HtmlRendering requires exactly one provider. Call `UseRazor` (Headless.HtmlRendering.Razor)."
                    : "Headless.HtmlRendering allows only one provider. Multiple providers were configured."
            );
        }

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(HtmlRenderingRegistration)))
        {
            throw new InvalidOperationException(
                "AddHeadlessHtmlRendering was already called on this service collection. Configure HTML rendering in a single AddHeadlessHtmlRendering call."
            );
        }

        services.AddSingleton(new HtmlRenderingRegistration());
        setup.Extensions[0].AddServices(services);

        return services;
    }

    private sealed record HtmlRenderingRegistration;
}
