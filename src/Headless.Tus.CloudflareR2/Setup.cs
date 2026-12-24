// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Headless.Checks;
using Headless.Hosting;
using Headless.Tus.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Tus;

/// <summary>Extension methods to select Cloudflare R2 as the TUS upload store.</summary>
[PublicAPI]
public static class SetupTusCloudflareR2
{
    extension(HeadlessTusSetupBuilder setup)
    {
        /// <summary>
        /// Uses <see cref="TusS3Store"/> backed by Cloudflare R2, binding
        /// <see cref="TusCloudflareR2StoreOptions"/> from the
        /// <see cref="TusCloudflareR2StoreOptions.SectionPath"/> (<c>Headless:Tus:CloudflareR2</c>) configuration
        /// section.
        /// </summary>
        /// <returns>The builder for chaining.</returns>
        /// <remarks><inheritdoc cref="UseCloudflareR2(HeadlessTusSetupBuilder, IConfiguration)" path="/remarks"/></remarks>
        public HeadlessTusSetupBuilder UseCloudflareR2()
        {
            setup.RegisterStore<TusS3Store>(static services =>
            {
                services.Configure<TusCloudflareR2StoreOptions, TusCloudflareR2StoreOptionsValidator>(
                    TusCloudflareR2StoreOptions.SectionPath
                );
                _AddCloudflareR2Core(services);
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
        // Keep TusS3StoreOptions validated on demand so startup validation throws one OptionsValidationException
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

        SetupTusS3.AddStoreCore(services, static provider => provider.GetRequiredService<TusR2S3ClientHolder>().Client);
    }
}
