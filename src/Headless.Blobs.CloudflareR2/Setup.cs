// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Amazon.S3;
using Headless.Blobs.CloudflareR2;
using Headless.Blobs.S3;
using Headless.Checks;
using Headless.Hosting;
using Headless.IO;
using Headless.Serializer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Blobs;

/// <summary>Extension methods to register the Cloudflare R2 blob storage provider.</summary>
[PublicAPI]
public static class SetupCloudflareR2Blob
{
    extension(HeadlessBlobsSetupBuilder setup)
    {
        /// <summary>
        /// Uses Cloudflare R2 as the default (unkeyed) <see cref="IBlobStorage"/>, binding
        /// <see cref="R2BlobStorageOptions"/> from the <see cref="R2BlobStorageOptions.SectionPath"/>
        /// (<c>Headless:Blobs:CloudflareR2</c>) configuration section.
        /// </summary>
        public HeadlessBlobsSetupBuilder UseCloudflareR2()
        {
            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(
                    R2BlobStorageOptions.SectionPath
                );
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses Cloudflare R2 as the default (unkeyed) <see cref="IBlobStorage"/>, reusing the S3 engine behind an R2-tuned client.</summary>
        public HeadlessBlobsSetupBuilder UseCloudflareR2(Action<R2BlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses Cloudflare R2 as the default (unkeyed) <see cref="IBlobStorage"/> with service provider-aware configuration.</summary>
        public HeadlessBlobsSetupBuilder UseCloudflareR2(Action<R2BlobStorageOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses Cloudflare R2 as the default (unkeyed) <see cref="IBlobStorage"/>, binding options from configuration.</summary>
        public HeadlessBlobsSetupBuilder UseCloudflareR2(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(configuration);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }
    }

    private static readonly R2BlobNamingNormalizer _Normalizer = new();
    private static readonly object _Sentinel = new();

    private static IServiceCollection _AddBlobsDefaultCore(IServiceCollection services)
    {
        // Defensive: this package RESOLVES TimeProvider, so it must also guarantee one exists. Without this,
        // installing the package standalone (no ServiceDefaults, no sibling that happens to register it) throws
        // 'No service for type TimeProvider' at resolve time.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<S3BlobClient>(serviceProvider => new S3BlobClient(
            R2ClientFactory.Create(serviceProvider.GetRequiredService<IOptions<R2BlobStorageOptions>>().Value),
            _Normalizer
        ));
        services.AddSingleton<IBlobStorage>(serviceProvider =>
            _CreateR2Storage(
                serviceProvider,
                serviceProvider.GetRequiredService<S3BlobClient>().Client,
                serviceProvider.GetRequiredService<IOptions<R2BlobStorageOptions>>().Value
            )
        );

        _RegisterHealthCheck(
            services,
            checkName: "blobs-cloudflare-r2",
            optionsName: Options.DefaultName,
            storeKey: null
        );

        // Deliberately NO IBlobContainerManager registration: R2's object-scoped tokens cannot create or manage
        // buckets, and ensuring a missing bucket would not make a later upload succeed. Because container
        // management is a separately-resolved DI capability (not a cast from IBlobStorage), omitting the
        // registration makes GetService/GetKeyedService<IBlobContainerManager> honestly return null for R2.
        // R2 bucket provisioning is out of band (IaC/dashboard). Do not copy the AWS registration.
        return services;
    }

    internal static IServiceCollection AddBlobsNamedCore(IServiceCollection services, string name)
    {
        services.TryAddSingleton(TimeProvider.System);

        // R2-safe behavior bound per-instance (named S3BlobStorageOptions) so coexisting AWS stores are
        // never affected by R2's forced defaults.
        services
            .AddOptions<S3BlobStorageOptions>(name)
            .Configure<IOptionsMonitor<R2BlobStorageOptions>>(
                (options, monitor) => _ApplyR2ForcedDefaults(options, monitor.Get(name).GetEffectiveEndpointUrl())
            );

        services.TryAddKeyedSingleton<S3BlobClient>(name, (serviceProvider, _) =>
            new S3BlobClient(
                R2ClientFactory.Create(
                    serviceProvider.GetRequiredService<IOptionsMonitor<R2BlobStorageOptions>>().Get(name)
                ),
                _Normalizer
            )
        );

        services.AddKeyedSingleton<IBlobStorage>(name, (serviceProvider, _) =>
            _CreateR2Storage(
                serviceProvider,
                serviceProvider.GetRequiredKeyedService<S3BlobClient>(name).Client,
                serviceProvider.GetRequiredService<IOptionsMonitor<R2BlobStorageOptions>>().Get(name)
            )
        );

        services.AddKeyedSingleton<IPresignedUrlBlobStorage>(name, (serviceProvider, _) =>
            (IPresignedUrlBlobStorage)serviceProvider.GetRequiredKeyedService<IBlobStorage>(name)
        );

        _RegisterHealthCheck(services, checkName: "blobs-cloudflare-r2-" + name, optionsName: name, storeKey: name);

        // Presigned URLs are a cast from the same instance (R2 supports SigV4 presigning), but container
        // management is not: no keyed IBlobContainerManager is registered for this named R2 instance, so
        // GetKeyedService<IBlobContainerManager>(name) honestly returns null. Do not add one.
        return services;
    }

    private static S3BlobStorage _CreateR2Storage(
        IServiceProvider serviceProvider,
        IAmazonS3 s3Client,
        R2BlobStorageOptions r2Options
    )
    {
        var mimeTypeProvider = serviceProvider.GetRequiredService<IMimeTypeProvider>();
        var timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
        var logger = serviceProvider.GetService<ILogger<S3BlobStorage>>() ?? NullLogger<S3BlobStorage>.Instance;

        var awsOptions = new S3BlobStorageOptions
        {
            CacheControl = r2Options.CacheControl,
            PublicContainerBaseUrls = new Dictionary<string, string>(
                r2Options.PublicContainerBaseUrls,
                StringComparer.OrdinalIgnoreCase
            ),
        };
        // A named client can outlive a configuration reload before the storage is first resolved.
        _ApplyR2ForcedDefaults(awsOptions, s3Client.Config.ServiceURL);

        var wrappedOptions = Options.Create(awsOptions);

        return awsOptions.PublicContainerBaseUrls.Count > 0
            ? new S3PublicUrlBlobStorage(s3Client, mimeTypeProvider, timeProvider, wrappedOptions, _Normalizer, logger)
            {
                OwnsClient = false,
                SupportsSourcePreconditions = false,
                StorageJsonOptions = StorageJson.ForHost(serviceProvider),
            }
            : new S3BlobStorage(s3Client, mimeTypeProvider, timeProvider, wrappedOptions, _Normalizer, logger)
            {
                OwnsClient = false,
                SupportsSourcePreconditions = false,
                StorageJsonOptions = StorageJson.ForHost(serviceProvider),
            };
    }

    private static void _RegisterHealthCheck(
        IServiceCollection services,
        string checkName,
        string optionsName,
        string? storeKey
    )
    {
        // Track only the registration contributed by AddHeadlessHealthCheck below so pruning when
        // HealthCheckContainerName is null never deletes an application-owned check with the same name.
        var hadExistingCheck = new ConditionalWeakTable<HealthCheckServiceOptions, object>();
        var ownedRegistrations = new ConditionalWeakTable<HealthCheckServiceOptions, HealthCheckRegistration>();

        services.Configure<HealthCheckServiceOptions>(healthOptions =>
        {
            if (healthOptions.Registrations.Any(r => string.Equals(r.Name, checkName, StringComparison.Ordinal)))
            {
                hadExistingCheck.AddOrUpdate(healthOptions, _Sentinel);
            }
        });

        services.AddHeadlessHealthCheck(
            checkName,
            (provider, cancellationToken) => _ProbeAsync(provider, optionsName, storeKey, cancellationToken),
            HeadlessHealthCheckTags.Blobs
        );

        services.Configure<HealthCheckServiceOptions>(healthOptions =>
        {
            if (hadExistingCheck.TryGetValue(healthOptions, out _))
            {
                return;
            }

            var added = healthOptions.Registrations.LastOrDefault(r =>
                string.Equals(r.Name, checkName, StringComparison.Ordinal)
            );

            if (added is not null)
            {
                ownedRegistrations.AddOrUpdate(healthOptions, added);
            }
        });

        // Prune only our registration when HealthCheckContainerName is not set, evaluated after every
        // IConfiguration / Action<TOptions> / Action<TOptions, IServiceProvider> delegate has run.
        services
            .AddOptions<HealthCheckServiceOptions>()
            .PostConfigure<IOptionsMonitor<R2BlobStorageOptions>>(
                (healthOptions, r2OptionsMonitor) =>
                {
                    if (r2OptionsMonitor.Get(optionsName).HealthCheckContainerName is not null)
                    {
                        return;
                    }

                    if (ownedRegistrations.TryGetValue(healthOptions, out var owned))
                    {
                        healthOptions.Registrations.Remove(owned);
                    }
                }
            );
    }

    private static async Task _ProbeAsync(
        IServiceProvider services,
        string optionsName,
        string? storeKey,
        CancellationToken cancellationToken
    )
    {
        var containerName = services
            .GetRequiredService<IOptionsMonitor<R2BlobStorageOptions>>()
            .Get(optionsName)
            .HealthCheckContainerName;

        if (string.IsNullOrWhiteSpace(containerName))
        {
            return;
        }

        var bucket = BlobLocationResolver.ResolveContainer(containerName, _Normalizer);
        var store = services.GetRequiredKeyedService<S3BlobClient>(storeKey);

        await store.ProbeBucketAsync(bucket, cancellationToken).ConfigureAwait(false);
    }

    private static void _ApplyR2ForcedDefaults(S3BlobStorageOptions options, string? endpoint)
    {
        // The SDK rejects UNSIGNED-PAYLOAD over HTTP.
        options.CannedAcl = null;
        options.UseChunkEncoding = false;
        options.DisablePayloadSigning = !R2ClientFactory.IsLoopbackHttp(endpoint);
    }
}

/// <summary>Extension methods to register the Cloudflare R2 blob storage provider as a named store.</summary>
[PublicAPI]
public static class SetupCloudflareR2BlobNamed
{
    extension(HeadlessBlobInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Cloudflare R2 for this named instance, binding <see cref="R2BlobStorageOptions"/> from the
        /// <c>Headless:Blobs:CloudflareR2:{name}</c> configuration section. Named instances read only their own
        /// sub-section and never inherit values from the default section.
        /// </summary>
        public HeadlessBlobInstanceBuilder UseCloudflareR2()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(R2BlobStorageOptions.SectionPath, name);

            instance.RegisterProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(sectionPath, name);
                SetupCloudflareR2Blob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses Cloudflare R2 for this named instance, resolvable as a keyed <see cref="IBlobStorage"/> or through <see cref="IBlobStorageProvider"/>.</summary>
        public HeadlessBlobInstanceBuilder UseCloudflareR2(Action<R2BlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(setupAction, name);
                SetupCloudflareR2Blob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses Cloudflare R2 for this named instance with service provider-aware configuration.</summary>
        public HeadlessBlobInstanceBuilder UseCloudflareR2(Action<R2BlobStorageOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(setupAction, name);
                SetupCloudflareR2Blob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses Cloudflare R2 for this named instance, binding options from configuration.</summary>
        public HeadlessBlobInstanceBuilder UseCloudflareR2(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<R2BlobStorageOptions, R2BlobStorageOptionsValidator>(configuration, name);
                SetupCloudflareR2Blob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }
    }
}
