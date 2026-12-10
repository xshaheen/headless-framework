// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Api;
using Headless.Checks;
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
    private const string _Feature = "aspnetcore-proxy";

    extension(HeadlessCloudflareSetupBuilder setup)
    {
        /// <summary>
        /// Registers the Cloudflare proxy with the default <see cref="CloudflareProxyOptions"/>: requests from a
        /// Cloudflare edge get the visitor's address, scheme, Ray ID, and location, and other requests pass with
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
            _UseCloudflareProxy(
                setup,
                static services =>
                    services.Configure<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(
                        (Action<CloudflareProxyOptions>?)null
                    )
            );

        /// <summary>Registers the Cloudflare proxy, binding <see cref="CloudflareProxyOptions"/> from configuration.</summary>
        /// <param name="configuration">The configuration section to bind, such as <c>Headless:Cloudflare:Proxy</c>.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">The proxy is already registered.</exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareProxy(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            return _UseCloudflareProxy(
                setup,
                services => services.Configure<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(configuration)
            );
        }

        /// <summary>Registers the Cloudflare proxy, configuring <see cref="CloudflareProxyOptions"/> through a delegate.</summary>
        /// <param name="setupAction">The delegate that configures the options.</param>
        /// <returns>The builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">The proxy is already registered.</exception>
        public HeadlessCloudflareSetupBuilder UseCloudflareProxy(Action<CloudflareProxyOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            return _UseCloudflareProxy(
                setup,
                services => services.Configure<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(setupAction)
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

            return _UseCloudflareProxy(
                setup,
                services => services.Configure<CloudflareProxyOptions, CloudflareProxyOptionsValidator>(setupAction)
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
        if (!setup.TryAddFeature(_Feature))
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

/// <summary>Marks a service collection where the Cloudflare proxy is registered.</summary>
internal sealed class CloudflareProxyRegistration;
