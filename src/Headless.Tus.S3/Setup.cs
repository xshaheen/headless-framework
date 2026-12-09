// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Headless.Checks;
using Headless.Hosting;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using tusdotnet.Interfaces;

namespace Headless.Tus;

/// <summary>Extension methods to select the S3 TUS store.</summary>
[PublicAPI]
public static class SetupTusS3
{
    /// <summary>
    /// The <see cref="IResourceProvisioner.Kind" /> of the tus upload bucket, which <c>resources provision -k</c> selects and
    /// a provisioner that needs the bucket selects in its <c>DependsOn</c>.
    /// </summary>
    public const string BucketResourceKind = "S3Bucket";

    extension(HeadlessTusSetupBuilder setup)
    {
        /// <summary>
        /// Uses <see cref="TusS3Store"/> as the host's tus store, with options bound from
        /// <paramref name="configuration"/> and validated at startup.
        /// </summary>
        /// <param name="configuration">The configuration section to bind <see cref="TusS3StoreOptions"/> from.</param>
        /// <returns>The builder for chaining.</returns>
        /// <remarks>
        /// Requires an <see cref="IAmazonS3"/> registration configured for the provider (for R2: path style,
        /// authentication region <c>auto</c>, and <c>WHEN_REQUIRED</c> checksums). An
        /// <c>ITusS3ObjectHeadersProvider</c> or <c>ITusFileIdProvider</c> the application registers is honored;
        /// otherwise the defaults apply. The bucket is registered as a provisioned resource of kind
        /// <c>S3Bucket</c>: a deploy step creates it with <c>resources provision</c>, and a starting host holds
        /// readiness until it exists.
        /// </remarks>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseS3(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterStore<TusS3Store>(services =>
            {
                services.Configure<TusS3StoreOptions, TusS3StoreOptionsValidator>(configuration);
                _AddStoreCore(services, static provider => provider.GetRequiredService<IAmazonS3>());
            });

            return setup;
        }

        /// <inheritdoc cref="UseS3(HeadlessTusSetupBuilder, IConfiguration)"/>
        /// <param name="setupAction">Delegate configuring <see cref="TusS3StoreOptions"/>.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseS3(Action<TusS3StoreOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterStore<TusS3Store>(services =>
            {
                services.Configure<TusS3StoreOptions, TusS3StoreOptionsValidator>(setupAction);
                _AddStoreCore(services, static provider => provider.GetRequiredService<IAmazonS3>());
            });

            return setup;
        }

        /// <inheritdoc cref="UseS3(HeadlessTusSetupBuilder, IConfiguration)"/>
        /// <param name="setupAction">Delegate configuring <see cref="TusS3StoreOptions"/> with access to the service provider.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseS3(Action<TusS3StoreOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterStore<TusS3Store>(services =>
            {
                services.Configure<TusS3StoreOptions, TusS3StoreOptionsValidator>(setupAction);
                _AddStoreCore(services, static provider => provider.GetRequiredService<IAmazonS3>());
            });

            return setup;
        }

        /// <summary>
        /// Uses <see cref="TusS3Store"/> backed by Cloudflare R2, constructing an internal R2-tuned
        /// <see cref="IAmazonS3"/> client without registering an ambient <see cref="IAmazonS3"/> in DI and forcing
        /// <see cref="TusS3Provider.R2"/>.
        /// </summary>
        /// <param name="configuration">The configuration section to bind <see cref="TusCloudflareR2StoreOptions"/> from.</param>
        /// <returns>The builder for chaining.</returns>
        /// <remarks>
        /// The internal client configures path-style addressing, authentication region <c>auto</c>, and
        /// <c>WHEN_REQUIRED</c> checksums. R2 buckets are treated as out-of-band infrastructure:
        /// <c>resources provision</c> verifies bucket existence without calling <c>PutBucket</c>, and
        /// <c>resources delete</c> purges store objects without calling <c>DeleteBucket</c>.
        /// </remarks>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseCloudflareR2(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterStore<TusS3Store>(services =>
            {
                services.Configure<TusCloudflareR2StoreOptions, TusCloudflareR2StoreOptionsValidator>(configuration);
                _AddCloudflareR2Core(services);
            });

            return setup;
        }

        /// <inheritdoc cref="UseCloudflareR2(HeadlessTusSetupBuilder, IConfiguration)"/>
        /// <param name="setupAction">Delegate configuring <see cref="TusCloudflareR2StoreOptions"/>.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseCloudflareR2(Action<TusCloudflareR2StoreOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterStore<TusS3Store>(services =>
            {
                services.Configure<TusCloudflareR2StoreOptions, TusCloudflareR2StoreOptionsValidator>(setupAction);
                _AddCloudflareR2Core(services);
            });

            return setup;
        }

        /// <inheritdoc cref="UseCloudflareR2(HeadlessTusSetupBuilder, IConfiguration)"/>
        /// <param name="setupAction">Delegate configuring <see cref="TusCloudflareR2StoreOptions"/> with access to the service provider.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseCloudflareR2(
            Action<TusCloudflareR2StoreOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterStore<TusS3Store>(services =>
            {
                services.Configure<TusCloudflareR2StoreOptions, TusCloudflareR2StoreOptionsValidator>(setupAction);
                _AddCloudflareR2Core(services);
            });

            return setup;
        }
    }

    private static void _AddCloudflareR2Core(IServiceCollection services)
    {
        // TusCloudflareR2StoreOptions already registers ValidateOnStart via Configure<TOptions, TValidator>.
        // Keep TusS3StoreOptions validated on demand so IStartupValidator throws one OptionsValidationException
        // instead of wrapping duplicate failures in an AggregateException.
        services
            .AddOptionValidator<TusS3StoreOptions, TusS3StoreOptionsValidator>()
            .AddOptions<TusS3StoreOptions>()
            .Configure<IOptions<TusCloudflareR2StoreOptions>>(static (target, source) => source.Value.CopyTo(target))
            .PostConfigure(static options => options.Provider = TusS3Provider.R2)
            .ValidateFluentValidation();

        services.TryAddSingleton(static provider =>
            TusR2S3ClientHolder.Create(provider.GetRequiredService<IOptions<TusCloudflareR2StoreOptions>>().Value)
        );

        _AddStoreCore(services, static provider => provider.GetRequiredService<TusR2S3ClientHolder>().Client);
    }

    private static void _AddStoreCore(IServiceCollection services, Func<IServiceProvider, IAmazonS3> resolveS3)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITusS3ObjectHeadersProvider, DefaultTusS3ObjectHeadersProvider>();
        // Lets the store read an upload's state once per tus request instead of once per store call.
        services.AddHttpContextAccessor();

        services.AddSingleton(provider => new TusS3Store(
            resolveS3(provider),
            provider.GetRequiredService<IOptions<TusS3StoreOptions>>().Value,
            // Registered by AddHeadlessTus: the store keeps each tenant's uploads apart once the application's
            // tenancy setup scopes uploads by tenant.
            provider.GetRequiredService<TusTenantScope>(),
            provider.GetRequiredService<ITusS3ObjectHeadersProvider>(),
            provider.GetService<ITusFileIdProvider>(),
            provider.GetService<ILoggerFactory>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<IHttpContextAccessor>()
        ));

        services.AddResourceProvisioner(provider => new TusS3BucketProvisioner(
            resolveS3(provider),
            provider.GetRequiredService<IOptions<TusS3StoreOptions>>().Value,
            provider.GetService<ILoggerFactory>()
        ));
    }
}
