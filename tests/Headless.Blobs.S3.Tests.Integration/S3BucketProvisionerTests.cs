// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Blobs.S3;
using Headless.Hosting;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<RustFsFixture>]
public sealed class S3BucketProvisionerTests(RustFsFixture fixture) : TestBase
{
    [Fact]
    public async Task should_provision_and_upload_through_r2_and_a_named_s3_compatible_store()
    {
        var container = $"My.Assets-{Guid.NewGuid():N}";
        var r2Bucket = container.Replace(".", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var compatibleBucket = container.ToLowerInvariant();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(options =>
            {
                options.AccountId = "local";
                options.AccessKeyId = RustFsFixture.AccessKey;
                options.SecretAccessKey = RustFsFixture.SecretKey;
                options.EndpointUrl = fixture.ConnectionString;
            });
            blobs.AddNamed(
                "archive",
                store =>
                    store.UseS3Compatible(
                        fixture.ConnectionString,
                        RustFsFixture.AccessKey,
                        RustFsFixture.SecretKey,
                        options => options.AllowInsecureHttp = true
                    )
            );
            blobs.AddS3BucketProvisioner(container, createOnLoopback: true);
            blobs.AddS3BucketProvisioner(container, storeName: "archive", createOnLoopback: true);
        });
        await using var provider = services.BuildServiceProvider();

        var resources = provider.GetServices<IResourceProvisioner>().ToArray();
        resources.Select(r => r.Name).Should().BeEquivalentTo([r2Bucket, "archive/" + compatibleBucket]);
        foreach (var resource in resources)
        {
            Func<Task> verify = () => resource.VerifyAsync(AbortToken);
            await verify.Should().ThrowAsync<ResourceProvisioningException>();
            (await resource.GetStatusAsync(AbortToken)).Should().ContainSingle().Which.Value.Should().Be("missing");
        }

        await provider.ProvisionResourcesAsync(AbortToken);
        foreach (var resource in resources)
        {
            await resource.VerifyAsync(AbortToken);
            (await resource.GetStatusAsync(AbortToken)).Should().ContainSingle().Which.Value.Should().Be("exists");
        }

        var location = new BlobLocation(container, "report.txt");
        var storage = provider.GetRequiredService<IBlobStorage>();
        var archive = provider.GetRequiredKeyedService<IBlobStorage>("archive");
        var client = provider.GetRequiredService<S3BlobClient>().Client;
        var archiveClient = provider.GetRequiredKeyedService<S3BlobClient>("archive").Client;
        client.Should().NotBeSameAs(archiveClient);
        provider.GetService<IBlobContainerManager>().Should().BeNull();

        await using var content = new MemoryStream("signed upload"u8.ToArray());
        await storage.UploadAsync(location, content, cancellationToken: AbortToken);
        (await archive.ExistsAsync(location, AbortToken)).Should().BeFalse();
        await archive.UploadAsync(location, content, cancellationToken: AbortToken);

        // Reprovisioning must leave both stores' data intact.
        await provider.ProvisionResourcesAsync(AbortToken);
        using var r2Object = await client.GetObjectAsync(r2Bucket, location.Path, AbortToken);
        using var archiveObject = await archiveClient.GetObjectAsync(compatibleBucket, location.Path, AbortToken);
        r2Object.ContentLength.Should().Be(content.Length);
        archiveObject.ContentLength.Should().Be(content.Length);
    }
}
