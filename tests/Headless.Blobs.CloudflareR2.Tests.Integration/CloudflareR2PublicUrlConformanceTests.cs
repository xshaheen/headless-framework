// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.IO;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class CloudflareR2PublicUrlConformanceTests : PublicUrlBlobStorageConformanceTests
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

    [Fact]
    public async Task get_public_url_normalizes_r2_dot_containing_containers_through_setup()
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["my.assets"] = "https://cdn.example.com/r2",
        };

        await using var storage = CreateStorageWithPublicUrls(mappings);
        var publicStorage = (IPublicUrlBlobStorage)storage;

        // R2BlobNamingNormalizer strips dots, so "my.assets" and "myassets" resolve to the same R2 bucket.
        publicStorage
            .GetPublicUrl(new BlobLocation("myassets", "logo.png"))!
            .AbsoluteUri.Should()
            .Be("https://cdn.example.com/r2/logo.png");
    }

    private IBlobStorage _Create(IReadOnlyDictionary<string, string>? containerBaseUrls)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseCloudflareR2(options =>
            {
                options.AccountId = "testacc";
                options.AccessKeyId = "ak";
                options.SecretAccessKey = "sk";

                if (containerBaseUrls is null)
                {
                    return;
                }

                foreach (var (container, baseUrl) in containerBaseUrls)
                {
                    options.PublicContainerBaseUrls[container] = baseUrl;
                }
            })
        );

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return provider.GetRequiredService<IBlobStorage>();
    }
}
