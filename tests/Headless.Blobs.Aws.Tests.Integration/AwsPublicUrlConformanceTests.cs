// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;
using Headless.Blobs;
using Headless.IO;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class AwsPublicUrlConformanceTests : PublicUrlBlobStorageConformanceTests
{
    private readonly List<ServiceProvider> _providers = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        _providers.Clear();
        await base.DisposeAsyncCore();
    }

    protected override IBlobStorage CreateStorageWithoutPublicUrls()
    {
        return _Create(containerBaseUrls: null);
    }

    protected override IBlobStorage CreateStorageWithPublicUrls(IReadOnlyDictionary<string, string> containerBaseUrls)
    {
        return _Create(containerBaseUrls);
    }

    private IBlobStorage _Create(IReadOnlyDictionary<string, string>? containerBaseUrls)
    {
        var awsSdkOptions = new AWSOptions
        {
            Credentials = new BasicAWSCredentials("ak", "sk"),
            DefaultClientConfig = { ServiceURL = "https://s3.example.com" },
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseAws(
                options =>
                {
                    if (containerBaseUrls is null)
                    {
                        return;
                    }

                    foreach (var (container, baseUrl) in containerBaseUrls)
                    {
                        options.PublicContainerBaseUrls[container] = baseUrl;
                    }
                },
                awsSdkOptions
            )
        );

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return provider.GetRequiredService<IBlobStorage>();
    }
}

public sealed class S3CompatiblePublicUrlConformanceTests : PublicUrlBlobStorageConformanceTests
{
    private readonly List<ServiceProvider> _providers = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        _providers.Clear();
        await base.DisposeAsyncCore();
    }

    protected override IBlobStorage CreateStorageWithoutPublicUrls()
    {
        return _Create(containerBaseUrls: null);
    }

    protected override IBlobStorage CreateStorageWithPublicUrls(IReadOnlyDictionary<string, string> containerBaseUrls)
    {
        return _Create(containerBaseUrls);
    }

    private IBlobStorage _Create(IReadOnlyDictionary<string, string>? containerBaseUrls)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseS3Compatible(
                "https://minio.example.com",
                "ak",
                "sk",
                options =>
                {
                    if (containerBaseUrls is null)
                    {
                        return;
                    }

                    foreach (var (container, baseUrl) in containerBaseUrls)
                    {
                        options.PublicContainerBaseUrls[container] = baseUrl;
                    }
                }
            )
        );

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return provider.GetRequiredService<IBlobStorage>();
    }
}
