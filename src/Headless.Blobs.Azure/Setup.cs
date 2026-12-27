// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Storage.Blobs;
using Headless.Blobs.Azure;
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

/// <summary>
/// Extension members that contribute the Azure Blob Storage provider to the Headless blob setup builder.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="BlobServiceClient"/> is resolved from DI by default. When no <c>clientFactory</c> is supplied,
/// a <see cref="BlobServiceClient"/> must be registered in DI before the store is resolved; otherwise resolution
/// throws when the store is first used, not at startup (<c>ValidateOnStart</c> cannot detect a missing DI
/// prerequisite). If you need different Azure accounts for different named stores, supply a per-store
/// <c>clientFactory</c> delegate:
/// </para>
/// <code>
/// services.AddHeadlessBlobs(blobs =>
/// {
///     // Default store — uses the ambient BlobServiceClient from DI:
///     blobs.UseAzure(options => options.MaxBulkParallelism = 8);
///
///     // Named store — uses a dedicated client for a second account:
///     blobs.AddNamed("archive", instance => instance.UseAzure(
///         setupAction: options => { },
///         clientFactory: sp => new BlobServiceClient(archiveConnectionString)));
/// });
/// </code>
/// <para>
/// Named stores also expose keyed <see cref="IPresignedUrlBlobStorage"/> forwards. Default presigned support is
/// discovered by casting the resolved <see cref="IBlobStorage"/>.
/// </para>
/// <para>
/// Each store contributes a readiness health check, <c>blobs-azure</c> for the default store and
/// <c>blobs-azure-{name}</c> for a named one, which reads one page of the account's container list.
/// </para>
/// </remarks>
public static class SetupAzureBlob
{
    private static readonly AzureBlobNamingNormalizer _Normalizer = new();

    extension(HeadlessBlobsSetupBuilder setup)
    {
        /// <summary>
        /// Uses Azure Blob Storage as the default (unkeyed) <see cref="IBlobStorage"/>, binding
        /// <see cref="AzureStorageOptions"/> from the <see cref="AzureStorageOptions.SectionPath"/>
        /// (<c>Headless:Blobs:Azure</c>) configuration section.
        /// </summary>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for the default store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobsSetupBuilder UseAzure(Func<IServiceProvider, BlobServiceClient>? clientFactory = null)
        {
            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(AzureStorageOptions.SectionPath);
                _AddBlobsDefaultCore(services, clientFactory);
            });

            return setup;
        }

        /// <summary>
        /// Uses Azure Blob Storage as the default (unkeyed) <see cref="IBlobStorage"/>.
        /// </summary>
        /// <param name="setupAction">Options configuration delegate.</param>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for the default store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobsSetupBuilder UseAzure(
            Action<AzureStorageOptions> setupAction,
            Func<IServiceProvider, BlobServiceClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services, clientFactory);
            });

            return setup;
        }

        /// <summary>
        /// Uses Azure Blob Storage as the default (unkeyed) <see cref="IBlobStorage"/> with
        /// service-provider-aware configuration.
        /// </summary>
        /// <param name="setupAction">Options configuration delegate.</param>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for the default store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobsSetupBuilder UseAzure(
            Action<AzureStorageOptions, IServiceProvider> setupAction,
            Func<IServiceProvider, BlobServiceClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services, clientFactory);
            });

            return setup;
        }

        /// <summary>
        /// Uses Azure Blob Storage as the default (unkeyed) <see cref="IBlobStorage"/>, binding options
        /// from configuration.
        /// </summary>
        /// <param name="configuration">Configuration section to bind.</param>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for the default store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobsSetupBuilder UseAzure(
            IConfiguration configuration,
            Func<IServiceProvider, BlobServiceClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(configuration);
                _AddBlobsDefaultCore(services, clientFactory);
            });

            return setup;
        }
    }

    private static IServiceCollection _AddBlobsDefaultCore(
        IServiceCollection services,
        Func<IServiceProvider, BlobServiceClient>? clientFactory
    )
    {
        // Defensive: this package RESOLVES TimeProvider, so it must also guarantee one exists. Without this,
        // installing the package standalone (no ServiceDefaults, no sibling that happens to register it) throws
        // 'No service for type TimeProvider' at resolve time.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new AzureBlobStoreClient(
            clientFactory is not null ? clientFactory(sp) : sp.GetRequiredService<BlobServiceClient>()
        ));
        services.AddSingleton<IBlobStorage>(sp =>
        {
            var mimeTypeProvider = sp.GetRequiredService<IMimeTypeProvider>();
            var timeProvider = sp.GetRequiredService<TimeProvider>();
            var options = sp.GetRequiredService<IOptions<AzureStorageOptions>>();
            var logger = sp.GetService<ILogger<AzureBlobStorage>>() ?? NullLogger<AzureBlobStorage>.Instance;
            var client = sp.GetRequiredService<AzureBlobStoreClient>().Client;

            return new AzureBlobStorage(client, mimeTypeProvider, timeProvider, options, _Normalizer, logger)
            {
                StorageJsonOptions = StorageJson.ForHost(sp),
            };
        });

        // Container lifecycle is a separately-resolved capability (not a cast from IBlobStorage), so the Azure
        // provider registers a dedicated manager. It shares the storage's BlobServiceClient (ambient DI or the
        // supplied client factory) but never disposes it.
        services.AddSingleton<IBlobContainerManager>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AzureStorageOptions>>().Value;
            var client = sp.GetRequiredService<AzureBlobStoreClient>().Client;

            return new AzureBlobContainerManager(client, _Normalizer, options.ContainerPublicAccessType);
        });

        services.AddHeadlessHealthCheck(
            "blobs-azure",
            (provider, cancellationToken) => _PingAsync(provider, name: null, cancellationToken),
            HeadlessHealthCheckTags.Blobs
        );

        return services;
    }

    internal static IServiceCollection AddBlobsNamedCore(
        IServiceCollection services,
        string name,
        Func<IServiceProvider, BlobServiceClient>? clientFactory
    )
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddKeyedSingleton(name, (sp, _) =>
            new AzureBlobStoreClient(
                clientFactory is not null ? clientFactory(sp) : sp.GetRequiredService<BlobServiceClient>()
            )
        );
        services.AddKeyedSingleton<IBlobStorage>(name, (sp, _) =>
        {
            var mimeTypeProvider = sp.GetRequiredService<IMimeTypeProvider>();
            var timeProvider = sp.GetRequiredService<TimeProvider>();
            var options = Options.Create(sp.GetRequiredService<IOptionsMonitor<AzureStorageOptions>>().Get(name));
            var logger = sp.GetService<ILogger<AzureBlobStorage>>() ?? NullLogger<AzureBlobStorage>.Instance;
            var client = sp.GetRequiredKeyedService<AzureBlobStoreClient>(name).Client;

            return new AzureBlobStorage(client, mimeTypeProvider, timeProvider, options, _Normalizer, logger)
            {
                StorageJsonOptions = StorageJson.ForHost(sp),
            };
        });

        services.AddKeyedSingleton<IPresignedUrlBlobStorage>(name, (sp, _) =>
            (IPresignedUrlBlobStorage)sp.GetRequiredKeyedService<IBlobStorage>(name)
        );

        // Keyed container-management capability for this named instance, registered as a separate service (not a
        // cast from the keyed storage) so it shares the per-instance BlobServiceClient and per-instance options.
        services.AddKeyedSingleton<IBlobContainerManager>(name, (sp, _) =>
        {
            var options = sp.GetRequiredService<IOptionsMonitor<AzureStorageOptions>>().Get(name);
            var client = sp.GetRequiredKeyedService<AzureBlobStoreClient>(name).Client;

            return new AzureBlobContainerManager(client, _Normalizer, options.ContainerPublicAccessType);
        });

        services.AddHeadlessHealthCheck(
            "blobs-azure-" + name,
            (provider, cancellationToken) => _PingAsync(provider, name, cancellationToken),
            HeadlessHealthCheckTags.Blobs
        );

        return services;
    }

    private static async Task _PingAsync(IServiceProvider services, string? name, CancellationToken cancellationToken)
    {
        var client = (
            name is null
                ? services.GetRequiredService<AzureBlobStoreClient>()
                : services.GetRequiredKeyedService<AzureBlobStoreClient>(name)
        ).Client;

        var optionsName = name ?? Options.DefaultName;
        var containerName = services
            .GetRequiredService<IOptionsMonitor<AzureStorageOptions>>()
            .Get(optionsName)
            .HealthCheckContainerName;

        if (containerName is not null)
        {
            var resolvedContainer = BlobLocationResolver.ResolveContainer(containerName, _Normalizer);

            // Least privilege: reading one container's properties needs only a container-scoped reader role.
            await client
                .GetBlobContainerClient(resolvedContainer)
                .GetPropertiesAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        // Reading one page of the container list is an authenticated round trip that needs no container name. Its
        // permission (containers/read) is part of the Storage Blob Data Reader role, unlike Get Account Information,
        // which needs an action only the Owner role carries.
        await using var pages = client
            .GetBlobContainersAsync(cancellationToken: cancellationToken)
            .AsPages(pageSizeHint: 1)
            .GetAsyncEnumerator(cancellationToken);

        await pages.MoveNextAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Extension members that contribute the Azure Blob Storage provider as a named store on
/// <see cref="HeadlessBlobInstanceBuilder"/>. See <see cref="SetupAzureBlob"/> for the client-resolution and
/// presigned-forwarding behavior.
/// </summary>
public static class SetupAzureBlobNamed
{
    extension(HeadlessBlobInstanceBuilder instance)
    {
        /// <summary>
        /// Uses Azure Blob Storage for this named instance, binding <see cref="AzureStorageOptions"/> from the
        /// <c>Headless:Blobs:Azure:{name}</c> configuration section. Named instances read only their own sub-section
        /// and never inherit values from the default section.
        /// </summary>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for this specific store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobInstanceBuilder UseAzure(Func<IServiceProvider, BlobServiceClient>? clientFactory = null)
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(AzureStorageOptions.SectionPath, name);

            instance.RegisterProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(sectionPath, name);
                SetupAzureBlob.AddBlobsNamedCore(services, name, clientFactory);
            });

            return instance;
        }

        /// <summary>
        /// Uses Azure Blob Storage for this named instance, resolvable as a keyed <see cref="IBlobStorage"/>
        /// or through <see cref="IBlobStorageProvider"/>.
        /// </summary>
        /// <param name="setupAction">Options configuration delegate.</param>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for this specific store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobInstanceBuilder UseAzure(
            Action<AzureStorageOptions> setupAction,
            Func<IServiceProvider, BlobServiceClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(setupAction, name);
                SetupAzureBlob.AddBlobsNamedCore(services, name, clientFactory);
            });

            return instance;
        }

        /// <summary>
        /// Uses Azure Blob Storage for this named instance with service-provider-aware configuration.
        /// </summary>
        /// <param name="setupAction">Options configuration delegate.</param>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for this specific store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobInstanceBuilder UseAzure(
            Action<AzureStorageOptions, IServiceProvider> setupAction,
            Func<IServiceProvider, BlobServiceClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(setupAction, name);
                SetupAzureBlob.AddBlobsNamedCore(services, name, clientFactory);
            });

            return instance;
        }

        /// <summary>
        /// Uses Azure Blob Storage for this named instance, binding options from configuration.
        /// </summary>
        /// <param name="configuration">Configuration section to bind.</param>
        /// <param name="clientFactory">
        /// Optional factory that supplies the <see cref="BlobServiceClient"/> for this specific store. Runs once per
        /// store and is shared by <see cref="IBlobStorage"/>, <see cref="IBlobContainerManager"/>, and the readiness
        /// health check. When <see langword="null"/> (the default), the ambient <see cref="BlobServiceClient"/>
        /// registered in DI is used.
        /// </param>
        public HeadlessBlobInstanceBuilder UseAzure(
            IConfiguration configuration,
            Func<IServiceProvider, BlobServiceClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<AzureStorageOptions, AzureStorageOptionsValidator>(configuration, name);
                SetupAzureBlob.AddBlobsNamedCore(services, name, clientFactory);
            });

            return instance;
        }
    }
}
