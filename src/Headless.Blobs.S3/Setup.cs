// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Extensions.NETCore.Setup;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs.S3;
using Headless.Checks;
using Headless.Hosting;
using Headless.IO;
using Headless.Serializer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Blobs;

/// <summary>Extension methods to register the AWS S3 blob storage provider.</summary>
[PublicAPI]
public static class SetupS3Blob
{
    /// <summary>Resource kind for blob buckets registered with <c>AddS3BucketProvisioner</c>.</summary>
    public const string BucketResourceKind = "BlobS3Bucket";

    private const string _CheckName = "blobs-s3";
    private static readonly S3BlobNamingNormalizer _Normalizer = new();

    extension(HeadlessBlobsSetupBuilder setup)
    {
        /// <summary>
        /// Registers a bucket readiness check and deploy step for an S3, S3-compatible, or Cloudflare R2 store.
        /// Remote endpoints are always verify-only. Startup verification never writes.
        /// </summary>
        /// <param name="container">The logical container name, normalized by the selected store.</param>
        /// <param name="storeName">The named store, or null for the default store.</param>
        /// <param name="createOnLoopback">Create the bucket if missing during provisioning on a loopback endpoint.</param>
        /// <param name="configureOnLoopback">Optional idempotent local setup, such as a CORS rule or bucket policy.
        /// Runs on every local provision with the store client, normalized bucket name and cancellation token.</param>
        /// <returns>The builder for chaining.</returns>
        public HeadlessBlobsSetupBuilder AddS3BucketProvisioner(
            string container,
            string? storeName = null,
            bool createOnLoopback = false,
            Func<IAmazonS3, string, CancellationToken, Task>? configureOnLoopback = null
        )
        {
            Argument.IsNotNullOrWhiteSpace(container);
            if (storeName is not null)
            {
                Argument.IsNotNullOrWhiteSpace(storeName);
            }

            setup.RegisterCrossCuttingExtension(services =>
                services.AddResourceProvisioner(provider => new S3BucketProvisioner(
                    provider.GetRequiredKeyedService<S3BlobClient>(storeName),
                    container,
                    storeName,
                    createOnLoopback,
                    configureOnLoopback
                ))
            );

            return setup;
        }

        /// <summary>
        /// Uses AWS S3 as the default (unkeyed) <see cref="IBlobStorage"/>, binding
        /// <see cref="S3BlobStorageOptions"/> from the <see cref="S3BlobStorageOptions.SectionPath"/>
        /// (<c>Headless:Blobs:S3</c>) configuration section.
        /// </summary>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobsSetupBuilder UseS3(AWSOptions? awsOptions = null)
        {
            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(
                    S3BlobStorageOptions.SectionPath
                );
                _AddBlobsDefaultCore(services, awsOptions);
            });

            return setup;
        }

        /// <summary>
        /// Uses AWS S3 as the default (unkeyed) <see cref="IBlobStorage"/>. The SDK resolves credentials and
        /// region through the standard AWS credential chain unless an explicit <paramref name="awsOptions"/> is
        /// supplied.
        /// </summary>
        /// <param name="setupAction">Configures S3 behavior options (ACL, chunk encoding, etc.).</param>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobsSetupBuilder UseS3(Action<S3BlobStorageOptions> setupAction, AWSOptions? awsOptions = null)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services, awsOptions);
            });

            return setup;
        }

        /// <summary>
        /// Uses AWS S3 as the default (unkeyed) <see cref="IBlobStorage"/> with service provider-aware
        /// configuration.
        /// </summary>
        /// <param name="setupAction">Configures S3 behavior options using the service provider.</param>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobsSetupBuilder UseS3(
            Action<S3BlobStorageOptions, IServiceProvider> setupAction,
            AWSOptions? awsOptions = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services, awsOptions);
            });

            return setup;
        }

        /// <summary>
        /// Uses AWS S3 as the default (unkeyed) <see cref="IBlobStorage"/>, binding behavior options from
        /// configuration.
        /// </summary>
        /// <param name="configuration">The configuration section to bind <see cref="S3BlobStorageOptions"/> from.</param>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobsSetupBuilder UseS3(IConfiguration configuration, AWSOptions? awsOptions = null)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(configuration);
                _AddBlobsDefaultCore(services, awsOptions);
            });

            return setup;
        }

        /// <summary>
        /// Uses an S3-compatible endpoint as the default (unkeyed) <see cref="IBlobStorage"/>, binding
        /// <see cref="S3CompatibleBlobStorageOptions"/> from the
        /// <see cref="S3CompatibleBlobStorageOptions.SectionPath"/> (<c>Headless:Blobs:S3Compatible</c>)
        /// configuration section.
        /// </summary>
        public HeadlessBlobsSetupBuilder UseS3Compatible()
        {
            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    S3CompatibleBlobStorageOptions.SectionPath
                );
                _AddS3CompatibleDefaultCore(services);
            });

            return setup;
        }

        /// <summary>
        /// Uses an S3-compatible endpoint (MinIO, Ceph RGW, Garage, and similar) as the default (unkeyed)
        /// <see cref="IBlobStorage"/>, with path-style addressing and the SDK checksum, ACL, and payload-signing
        /// behavior those servers accept.
        /// </summary>
        /// <param name="serviceUrl">Absolute endpoint URL. A plaintext <c>http://</c> URL also needs <see cref="S3CompatibleBlobStorageOptions.AllowInsecureHttp"/>.</param>
        /// <param name="accessKeyId">The access key id.</param>
        /// <param name="secretAccessKey">The secret access key.</param>
        /// <param name="configure">Optionally adjusts the remaining options, such as <see cref="S3CompatibleBlobStorageOptions.AllowInsecureHttp"/>.</param>
        public HeadlessBlobsSetupBuilder UseS3Compatible(
            string serviceUrl,
            string accessKeyId,
            string secretAccessKey,
            Action<S3CompatibleBlobStorageOptions>? configure = null
        )
        {
            return setup.UseS3Compatible(S3CompatibleSetup(serviceUrl, accessKeyId, secretAccessKey, configure));
        }

        /// <summary>Uses an S3-compatible endpoint as the default (unkeyed) <see cref="IBlobStorage"/>.</summary>
        /// <param name="setupAction">Configures the endpoint, credentials, and options.</param>
        public HeadlessBlobsSetupBuilder UseS3Compatible(Action<S3CompatibleBlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    setupAction
                );
                _AddS3CompatibleDefaultCore(services);
            });

            return setup;
        }

        /// <summary>
        /// Uses an S3-compatible endpoint as the default (unkeyed) <see cref="IBlobStorage"/> with service
        /// provider-aware configuration.
        /// </summary>
        /// <param name="setupAction">Configures the endpoint, credentials, and options using the service provider.</param>
        public HeadlessBlobsSetupBuilder UseS3Compatible(
            Action<S3CompatibleBlobStorageOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    setupAction
                );
                _AddS3CompatibleDefaultCore(services);
            });

            return setup;
        }

        /// <summary>
        /// Uses an S3-compatible endpoint as the default (unkeyed) <see cref="IBlobStorage"/>, binding
        /// <see cref="S3CompatibleBlobStorageOptions"/> from configuration.
        /// </summary>
        /// <param name="configuration">The configuration section to bind <see cref="S3CompatibleBlobStorageOptions"/> from.</param>
        public HeadlessBlobsSetupBuilder UseS3Compatible(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    configuration
                );
                _AddS3CompatibleDefaultCore(services);
            });

            return setup;
        }
    }

    internal static Action<S3CompatibleBlobStorageOptions> S3CompatibleSetup(
        string serviceUrl,
        string accessKeyId,
        string secretAccessKey,
        Action<S3CompatibleBlobStorageOptions>? configure
    )
    {
        Argument.IsNotNullOrWhiteSpace(serviceUrl);
        Argument.IsNotNullOrWhiteSpace(accessKeyId);
        Argument.IsNotNullOrWhiteSpace(secretAccessKey);

        return options =>
        {
            options.ServiceUrl = serviceUrl;
            options.AccessKeyId = accessKeyId;
            options.SecretAccessKey = secretAccessKey;
            configure?.Invoke(options);
        };
    }

    private static IServiceCollection _AddS3CompatibleDefaultCore(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(serviceProvider => new S3BlobClient(
            S3ClientFactory.CreateS3Compatible(
                serviceProvider.GetRequiredService<IOptions<S3CompatibleBlobStorageOptions>>().Value
            ),
            _Normalizer
        ));
        services.AddSingleton<IBlobStorage>(serviceProvider =>
            _CreateS3CompatibleStorage(
                serviceProvider,
                serviceProvider.GetRequiredService<S3BlobClient>().Client,
                serviceProvider.GetRequiredService<IOptions<S3CompatibleBlobStorageOptions>>().Value
            )
        );

        _AddContainerManager(services, storeKey: null);

        _AddHealthCheck(services, _CheckName, storeKey: null, static serviceProvider =>
            serviceProvider
                .GetRequiredService<IOptionsMonitor<S3CompatibleBlobStorageOptions>>()
                .Get(Options.DefaultName)
                .HealthCheckContainerName
        );

        return services;
    }

    internal static IServiceCollection AddS3CompatibleNamedCore(IServiceCollection services, string name)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddKeyedSingleton(name, (serviceProvider, _) =>
            new S3BlobClient(
                S3ClientFactory.CreateS3Compatible(
                    serviceProvider.GetRequiredService<IOptionsMonitor<S3CompatibleBlobStorageOptions>>().Get(name)
                ),
                _Normalizer
            )
        );
        services.AddKeyedSingleton<IBlobStorage>(name, (serviceProvider, _) =>
            _CreateS3CompatibleStorage(
                serviceProvider,
                serviceProvider.GetRequiredKeyedService<S3BlobClient>(name).Client,
                serviceProvider.GetRequiredService<IOptionsMonitor<S3CompatibleBlobStorageOptions>>().Get(name)
            )
        );

        services.AddKeyedSingleton<IPresignedUrlBlobStorage>(name, (serviceProvider, _) =>
            (IPresignedUrlBlobStorage)serviceProvider.GetRequiredKeyedService<IBlobStorage>(name)
        );

        _AddContainerManager(services, name);

        _AddHealthCheck(services, _CheckName + "-" + name, storeKey: name, serviceProvider =>
            serviceProvider
                .GetRequiredService<IOptionsMonitor<S3CompatibleBlobStorageOptions>>()
                .Get(name)
                .HealthCheckContainerName
        );

        return services;
    }

    private static S3BlobStorage _CreateS3CompatibleStorage(
        IServiceProvider serviceProvider,
        IAmazonS3 s3Client,
        S3CompatibleBlobStorageOptions options
    )
    {
        var storageOptions = new S3BlobStorageOptions();
        S3ClientFactory.ApplyS3CompatibleDefaults(storageOptions, options);
        var mimeTypeProvider = serviceProvider.GetRequiredService<IMimeTypeProvider>();
        var timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
        var logger = serviceProvider.GetService<ILogger<S3BlobStorage>>() ?? NullLogger<S3BlobStorage>.Instance;
        var wrappedOptions = Options.Create(storageOptions);
        var normalizer = new S3BlobNamingNormalizer();

        return _CreateS3Storage(
            s3Client,
            mimeTypeProvider,
            timeProvider,
            wrappedOptions,
            normalizer,
            logger,
            StorageJson.ForHost(serviceProvider)
        );
    }

    private static S3BlobStorage _CreateS3Storage(
        IAmazonS3 s3Client,
        IMimeTypeProvider mimeTypeProvider,
        TimeProvider timeProvider,
        IOptions<S3BlobStorageOptions> options,
        IBlobNamingNormalizer normalizer,
        ILogger<S3BlobStorage> logger,
        JsonSerializerOptions storageJsonOptions
    )
    {
        // The store's S3BlobClient owns and disposes the client, which the readiness check also probes.
        return options.Value.PublicContainerBaseUrls.Count > 0
            ? new S3PublicUrlBlobStorage(s3Client, mimeTypeProvider, timeProvider, options, normalizer, logger)
            {
                OwnsClient = false,
                StorageJsonOptions = storageJsonOptions,
            }
            : new S3BlobStorage(s3Client, mimeTypeProvider, timeProvider, options, normalizer, logger)
            {
                OwnsClient = false,
                StorageJsonOptions = storageJsonOptions,
            };
    }

    private static IServiceCollection _AddBlobsDefaultCore(IServiceCollection services, AWSOptions? awsOptions)
    {
        // Defensive: this package RESOLVES TimeProvider, so it must also guarantee one exists. Without this,
        // installing the package standalone (no ServiceDefaults, no sibling that happens to register it) throws
        // 'No service for type TimeProvider' at resolve time.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(_ => new S3BlobClient(S3ClientFactory.Create(awsOptions), _Normalizer));
        services.AddSingleton<IBlobStorage>(serviceProvider =>
        {
            var mimeTypeProvider = serviceProvider.GetRequiredService<IMimeTypeProvider>();
            var timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
            var options = serviceProvider.GetRequiredService<IOptions<S3BlobStorageOptions>>();
            var logger = serviceProvider.GetService<ILogger<S3BlobStorage>>() ?? NullLogger<S3BlobStorage>.Instance;
            var s3Client = serviceProvider.GetRequiredService<S3BlobClient>().Client;

            return _CreateS3Storage(
                s3Client,
                mimeTypeProvider,
                timeProvider,
                options,
                new S3BlobNamingNormalizer(),
                logger,
                StorageJson.ForHost(serviceProvider)
            );
        });

        _AddContainerManager(services, storeKey: null);

        _AddHealthCheck(services, _CheckName, storeKey: null, static serviceProvider =>
            serviceProvider
                .GetRequiredService<IOptionsMonitor<S3BlobStorageOptions>>()
                .Get(Options.DefaultName)
                .HealthCheckContainerName
        );

        return services;
    }

    internal static IServiceCollection AddBlobsNamedCore(
        IServiceCollection services,
        string name,
        AWSOptions? awsOptions
    )
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddKeyedSingleton(name, (_, _) =>
            new S3BlobClient(S3ClientFactory.Create(awsOptions), _Normalizer)
        );
        services.AddKeyedSingleton<IBlobStorage>(name, (serviceProvider, _) =>
        {
            var mimeTypeProvider = serviceProvider.GetRequiredService<IMimeTypeProvider>();
            var timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
            var options = Options.Create(
                serviceProvider.GetRequiredService<IOptionsMonitor<S3BlobStorageOptions>>().Get(name)
            );
            var logger = serviceProvider.GetService<ILogger<S3BlobStorage>>() ?? NullLogger<S3BlobStorage>.Instance;
            var s3Client = serviceProvider.GetRequiredKeyedService<S3BlobClient>(name).Client;

            return _CreateS3Storage(
                s3Client,
                mimeTypeProvider,
                timeProvider,
                options,
                new S3BlobNamingNormalizer(),
                logger,
                StorageJson.ForHost(serviceProvider)
            );
        });

        services.AddKeyedSingleton<IPresignedUrlBlobStorage>(name, (serviceProvider, _) =>
            (IPresignedUrlBlobStorage)serviceProvider.GetRequiredKeyedService<IBlobStorage>(name)
        );

        _AddContainerManager(services, name);

        _AddHealthCheck(services, _CheckName + "-" + name, storeKey: name, serviceProvider =>
            serviceProvider
                .GetRequiredService<IOptionsMonitor<S3BlobStorageOptions>>()
                .Get(name)
                .HealthCheckContainerName
        );

        return services;
    }

    private static void _AddContainerManager(IServiceCollection services, string? storeKey)
    {
        services.AddKeyedSingleton<IBlobContainerManager>(storeKey, (provider, key) =>
            new S3BlobContainerManager(provider.GetRequiredKeyedService<S3BlobClient>(key).Client, _Normalizer)
            {
                OwnsClient = false,
            }
        );
    }

    private static void _AddHealthCheck(
        IServiceCollection services,
        string checkName,
        string? storeKey,
        Func<IServiceProvider, string?> getContainerName
    )
    {
        services.AddHeadlessHealthCheck(
            checkName,
            (serviceProvider, cancellationToken) =>
                _ProbeAsync(serviceProvider, storeKey, getContainerName(serviceProvider), cancellationToken),
            HeadlessHealthCheckTags.Blobs
        );
    }

    private static async Task _ProbeAsync(
        IServiceProvider services,
        string? storeKey,
        string? containerName,
        CancellationToken cancellationToken
    )
    {
        var store = services.GetRequiredKeyedService<S3BlobClient>(storeKey);

        if (containerName is not null)
        {
            // Listing one key needs only s3:ListBucket on that bucket, and fails when the bucket is missing.
            var bucket = BlobLocationResolver.ResolveContainer(containerName, _Normalizer);

            await store.ProbeBucketAsync(bucket, cancellationToken).ConfigureAwait(false);

            return;
        }

        // One page of the bucket list is an authenticated round trip that needs no bucket name. It needs
        // s3:ListAllMyBuckets, which a bucket-scoped policy often lacks: set HealthCheckContainerName for those.
        await store
            .Client.ListBucketsAsync(new ListBucketsRequest { MaxBuckets = 1 }, cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>Extension methods to register the AWS S3 blob storage provider as a named store.</summary>
[PublicAPI]
public static class SetupS3BlobNamed
{
    extension(HeadlessBlobInstanceBuilder instance)
    {
        /// <summary>
        /// Uses AWS S3 for this named instance, binding <see cref="S3BlobStorageOptions"/> from the
        /// <c>Headless:Blobs:S3:{name}</c> configuration section. Named instances read only their own sub-section
        /// and never inherit values from the default section.
        /// </summary>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobInstanceBuilder UseS3(AWSOptions? awsOptions = null)
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(S3BlobStorageOptions.SectionPath, name);

            instance.RegisterProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(sectionPath, name);
                SetupS3Blob.AddBlobsNamedCore(services, name, awsOptions);
            });

            return instance;
        }

        /// <summary>
        /// Uses AWS S3 for this named instance, resolvable as a keyed <see cref="IBlobStorage"/> or through
        /// <see cref="IBlobStorageProvider"/>.
        /// </summary>
        /// <param name="setupAction">Configures S3 behavior options (ACL, chunk encoding, etc.).</param>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobInstanceBuilder UseS3(
            Action<S3BlobStorageOptions> setupAction,
            AWSOptions? awsOptions = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(setupAction, name);
                SetupS3Blob.AddBlobsNamedCore(services, name, awsOptions);
            });

            return instance;
        }

        /// <summary>
        /// Uses AWS S3 for this named instance with service provider-aware configuration.
        /// </summary>
        /// <param name="setupAction">Configures S3 behavior options using the service provider.</param>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobInstanceBuilder UseS3(
            Action<S3BlobStorageOptions, IServiceProvider> setupAction,
            AWSOptions? awsOptions = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(setupAction, name);
                SetupS3Blob.AddBlobsNamedCore(services, name, awsOptions);
            });

            return instance;
        }

        /// <summary>
        /// Uses AWS S3 for this named instance, binding behavior options from configuration.
        /// </summary>
        /// <param name="configuration">The configuration section to bind <see cref="S3BlobStorageOptions"/> from.</param>
        /// <param name="awsOptions">
        /// Optional per-store AWS SDK options (region, credentials, endpoint). When <see langword="null"/> the
        /// SDK credential and region chain applies.
        /// </param>
        public HeadlessBlobInstanceBuilder UseS3(IConfiguration configuration, AWSOptions? awsOptions = null)
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<S3BlobStorageOptions, S3BlobStorageOptionsValidator>(configuration, name);
                SetupS3Blob.AddBlobsNamedCore(services, name, awsOptions);
            });

            return instance;
        }

        /// <summary>
        /// Uses an S3-compatible endpoint for this named instance, binding
        /// <see cref="S3CompatibleBlobStorageOptions"/> from the <c>Headless:Blobs:S3Compatible:{name}</c>
        /// configuration section. Named instances read only their own sub-section and never inherit values from
        /// the default section.
        /// </summary>
        public HeadlessBlobInstanceBuilder UseS3Compatible()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(S3CompatibleBlobStorageOptions.SectionPath, name);

            instance.RegisterProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    sectionPath,
                    name
                );
                SetupS3Blob.AddS3CompatibleNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>
        /// Uses an S3-compatible endpoint (MinIO, Ceph RGW, Garage, and similar) for this named instance,
        /// resolvable as a keyed <see cref="IBlobStorage"/> or through <see cref="IBlobStorageProvider"/>.
        /// </summary>
        /// <param name="serviceUrl">Absolute endpoint URL. A plaintext <c>http://</c> URL also needs <see cref="S3CompatibleBlobStorageOptions.AllowInsecureHttp"/>.</param>
        /// <param name="accessKeyId">The access key id.</param>
        /// <param name="secretAccessKey">The secret access key.</param>
        /// <param name="configure">Optionally adjusts the remaining options, such as <see cref="S3CompatibleBlobStorageOptions.AllowInsecureHttp"/>.</param>
        public HeadlessBlobInstanceBuilder UseS3Compatible(
            string serviceUrl,
            string accessKeyId,
            string secretAccessKey,
            Action<S3CompatibleBlobStorageOptions>? configure = null
        )
        {
            return instance.UseS3Compatible(
                SetupS3Blob.S3CompatibleSetup(serviceUrl, accessKeyId, secretAccessKey, configure)
            );
        }

        /// <summary>Uses an S3-compatible endpoint for this named instance.</summary>
        /// <param name="setupAction">Configures the endpoint, credentials, and options.</param>
        public HeadlessBlobInstanceBuilder UseS3Compatible(Action<S3CompatibleBlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    setupAction,
                    name
                );
                SetupS3Blob.AddS3CompatibleNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses an S3-compatible endpoint for this named instance with service provider-aware configuration.</summary>
        /// <param name="setupAction">Configures the endpoint, credentials, and options using the service provider.</param>
        public HeadlessBlobInstanceBuilder UseS3Compatible(
            Action<S3CompatibleBlobStorageOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    setupAction,
                    name
                );
                SetupS3Blob.AddS3CompatibleNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>
        /// Uses an S3-compatible endpoint for this named instance, binding
        /// <see cref="S3CompatibleBlobStorageOptions"/> from configuration.
        /// </summary>
        /// <param name="configuration">The configuration section to bind <see cref="S3CompatibleBlobStorageOptions"/> from.</param>
        public HeadlessBlobInstanceBuilder UseS3Compatible(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<S3CompatibleBlobStorageOptions, S3CompatibleBlobStorageOptionsValidator>(
                    configuration,
                    name
                );
                SetupS3Blob.AddS3CompatibleNamedCore(services, name);
            });

            return instance;
        }
    }
}
