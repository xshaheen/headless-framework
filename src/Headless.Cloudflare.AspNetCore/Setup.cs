// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Api;
using Headless.Checks;
using Headless.IpGeolocation;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Cloudflare;

/// <summary>Registers the Cloudflare proxy and adds it to the request pipeline.</summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class SetupCloudflareProxy
{
    internal const string Feature = "aspnetcore-proxy";

    extension(HeadlessCloudflareSetupBuilder setup)
    {
        /// <summary>
        /// Registers the Cloudflare proxy, binding <see cref="CloudflareProxyOptions"/> from the
        /// <see cref="CloudflareProxyOptions.SectionPath"/> (<c>Headless:Cloudflare:Proxy</c>) configuration section
        /// when <see cref="IConfiguration"/> is registered, or using defaults: requests from a Cloudflare edge get the
        /// visitor's address, scheme, Ray ID, and location, and other requests pass with
        /// <see cref="ICloudflareRequestFeature.IsFromCloudflare"/> off. Add the middleware with
        /// <c>app.UseCloudflareProxy()</c>.
        /// </summary>
        /// <remarks>
        /// The proxy reads <see cref="ICloudflareIpRangeProvider"/>, so <c>AddHeadlessCloudflare</c> registers the
        /// compiled-in ranges when the application does not call <c>UseIpRanges</c>.
        /// </remarks>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">The proxy is already registered.</exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareProxy() =>
            _UseCloudflareProxy(setup, static services =>
                services.ConfigureOptionalSection<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(
                    CloudflareProxyOptions.SectionPath
                )
            );

        /// <summary>Registers the Cloudflare proxy, binding <see cref="CloudflareProxyOptions"/> from configuration.</summary>
        /// <param name="configuration">The configuration section to bind, such as <c>Headless:Cloudflare:Proxy</c>.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">The proxy is already registered.</exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareProxy(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            return _UseCloudflareProxy(setup, services =>
                services.Configure<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(configuration)
            );
        }

        /// <summary>Registers the Cloudflare proxy, configuring <see cref="CloudflareProxyOptions"/> through a delegate.</summary>
        /// <param name="setupAction">The delegate that configures the options.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">The proxy is already registered.</exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareProxy(Action<CloudflareProxyOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            return _UseCloudflareProxy(setup, services =>
                services.Configure<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(setupAction)
            );
        }

        /// <summary>
        /// Registers the Cloudflare proxy, configuring <see cref="CloudflareProxyOptions"/> through a delegate that can
        /// read services.
        /// </summary>
        /// <param name="setupAction">The delegate that configures the options.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">The proxy is already registered.</exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareProxy(
            Action<CloudflareProxyOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            return _UseCloudflareProxy(setup, services =>
                services.Configure<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(setupAction)
            );
        }
    }

    extension(IApplicationBuilder app)
    {
        /// <summary>
        /// Adds the Cloudflare proxy to the pipeline. Call it first, before <c>UseHeadless()</c>, and pass
        /// <c>UseForwardedHeaders = false</c> to <c>UseHeadless()</c>: every later step then sees the visitor's address
        /// and scheme. A second call adds nothing.
        /// </summary>
        /// <returns>The application builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// <c>UseHeadless()</c> already ran on this pipeline, or <c>UseCloudflareProxy()</c> was not called on the
        /// <c>AddHeadlessCloudflare</c> builder.
        /// </exception>
        public IApplicationBuilder UseCloudflareProxy()
        {
            Argument.IsNotNull(app);

            if (app.Properties.ContainsKey(HeadlessApiPipelineKeys.CloudflareProxyApplied))
            {
                return app;
            }

            if (app.Properties.ContainsKey(HeadlessApiPipelineKeys.DefaultsApplied))
            {
                throw new InvalidOperationException(
                    "app.UseCloudflareProxy() must run before app.UseHeadless(), so the forwarded-headers, rate-limit, "
                        + "and logging steps see the visitor's address. Move app.UseCloudflareProxy() above "
                        + "app.UseHeadless(options => options.UseForwardedHeaders = false)."
                );
            }

            if (app.ApplicationServices.GetService<CloudflareProxyRegistration>() is null)
            {
                throw new InvalidOperationException(
                    "The Cloudflare proxy is not registered. Call "
                        + "services.AddHeadlessCloudflare(cloudflare => cloudflare.UseCloudflareProxy(...)) first."
                );
            }

            app.Properties[HeadlessApiPipelineKeys.CloudflareProxyApplied] = true;

            return app.UseMiddleware<CloudflareProxyMiddleware>();
        }
    }

    private static HeadlessCloudflareSetupBuilder _UseCloudflareProxy(
        HeadlessCloudflareSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        if (!setup.TryAddFeature(Feature))
        {
            throw new InvalidOperationException(
                "The Cloudflare proxy is already registered. Call UseCloudflareProxy once."
            );
        }

        setup.RequiresIpRanges = true;
        setup.Registrations.Add(services =>
        {
            configureOptions(services);
            services.TryAddSingleton<CloudflareProxyRegistration>();
            services.AddHttpContextAccessor();
            services.AddLogEnricher<CloudflareLogEnricher>();
        });

        return setup;
    }
}

/// <summary>Registers <see cref="ICloudflareIpLocation"/> backed by the visitor location Cloudflare verified.</summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class SetupCloudflareGeolocation
{
    private const string _Feature = "aspnetcore-geolocation";

    extension(HeadlessCloudflareSetupBuilder setup)
    {
        /// <summary>
        /// Registers <see cref="ICloudflareIpLocation"/>, binding <see cref="CloudflareGeolocationOptions"/> from the
        /// <see cref="CloudflareGeolocationOptions.SectionPath"/> (<c>Headless:Cloudflare:Geolocation</c>)
        /// configuration section when <see cref="IConfiguration"/> is registered, or using defaults: the location of a
        /// request <c>UseCloudflareProxy()</c> verified, with empty values filled from a registered
        /// <see cref="IIpGeolocator"/> (<see cref="CloudflareGeolocationFallbackMode.EnrichWithGeolocator"/>).
        /// </summary>
        /// <remarks>
        /// Requires <c>UseCloudflareProxy</c> in the same <c>AddHeadlessCloudflare</c> call and
        /// <c>app.UseCloudflareProxy()</c> in the request pipeline so requests from Cloudflare are verified. Without
        /// the middleware in the pipeline, no request is verified and <see cref="IIpGeolocator"/> locates the socket
        /// peer (the Cloudflare edge behind Cloudflare).
        /// </remarks>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// The Cloudflare geolocation is already registered, or <c>UseCloudflareProxy</c> was not called in the same
        /// <c>AddHeadlessCloudflare</c> block.
        /// </exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareGeolocation() =>
            _UseCloudflareGeolocation(setup, static services =>
                services.ConfigureOptionalSection<CloudflareGeolocationOptions, CloudflareGeolocationOptionsValidator>(
                    CloudflareGeolocationOptions.SectionPath
                )
            );

        /// <summary>
        /// Registers <see cref="ICloudflareIpLocation"/>, binding <see cref="CloudflareGeolocationOptions"/> from
        /// configuration.
        /// </summary>
        /// <param name="configuration">The configuration section to bind, such as <c>Headless:Cloudflare:Geolocation</c>.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// The Cloudflare geolocation is already registered, or <c>UseCloudflareProxy</c> was not called in the same
        /// <c>AddHeadlessCloudflare</c> block.
        /// </exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareGeolocation(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            return _UseCloudflareGeolocation(setup, services =>
                services.Configure<CloudflareGeolocationOptions, CloudflareGeolocationOptionsValidator>(configuration)
            );
        }

        /// <summary>
        /// Registers <see cref="ICloudflareIpLocation"/>, configuring <see cref="CloudflareGeolocationOptions"/> through a
        /// delegate.
        /// </summary>
        /// <param name="setupAction">The delegate that configures the options.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// The Cloudflare geolocation is already registered, or <c>UseCloudflareProxy</c> was not called in the same
        /// <c>AddHeadlessCloudflare</c> block.
        /// </exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareGeolocation(Action<CloudflareGeolocationOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            return _UseCloudflareGeolocation(setup, services =>
                services.Configure<CloudflareGeolocationOptions, CloudflareGeolocationOptionsValidator>(setupAction)
            );
        }

        /// <summary>
        /// Registers <see cref="ICloudflareIpLocation"/>, configuring <see cref="CloudflareGeolocationOptions"/> through a
        /// delegate that can read services.
        /// </summary>
        /// <param name="setupAction">The delegate that configures the options.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// The Cloudflare geolocation is already registered, or <c>UseCloudflareProxy</c> was not called in the same
        /// <c>AddHeadlessCloudflare</c> block.
        /// </exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareGeolocation(
            Action<CloudflareGeolocationOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            return _UseCloudflareGeolocation(setup, services =>
                services.Configure<CloudflareGeolocationOptions, CloudflareGeolocationOptionsValidator>(setupAction)
            );
        }
    }

    private static HeadlessCloudflareSetupBuilder _UseCloudflareGeolocation(
        HeadlessCloudflareSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        if (!setup.TryAddFeature(_Feature))
        {
            throw new InvalidOperationException(
                "The Cloudflare geolocation is already registered. Call UseCloudflareGeolocation once."
            );
        }

        setup.Registrations.Add(services =>
        {
            if (!setup.HasFeature(SetupCloudflareProxy.Feature))
            {
                throw new InvalidOperationException(
                    "UseCloudflareGeolocation requires UseCloudflareProxy so requests from Cloudflare are verified. "
                        + "Call UseCloudflareProxy() in the same AddHeadlessCloudflare(...) block and "
                        + "app.UseCloudflareProxy() in the pipeline."
                );
            }

            configureOptions(services);
            services.AddHttpContextAccessor();
            services.Replace(ServiceDescriptor.Scoped<ICloudflareIpLocation, CloudflareIpLocation>());
        });

        return setup;
    }
}

/// <summary>Marks a service collection where the Cloudflare proxy is registered.</summary>
internal sealed class CloudflareProxyRegistration;
