// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Blobs.CloudflareR2;
using Headless.Blobs.S3;
using Headless.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// Verifies <c>AddHeadlessBlobs</c> default + named registration for Cloudflare R2 (reusing the S3 engine), and
/// that R2's forced behavior settings are bound per-instance and do not leak into a coexisting AWS store.
/// Registration-shape only — client construction is lazy and no network calls are made.
/// </summary>
public sealed class CloudflareR2BlobsRegistrationTests
{
    private static ServiceCollection _CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.TryAddSingleton(TimeProvider.System);

        return services;
    }

    private static void _ConfigureR2(R2BlobStorageOptions options)
    {
        options.AccountId = "test-account";
        options.AccessKeyId = "test-access-key";
        options.SecretAccessKey = "test-secret-key";
    }

    [Fact]
    public async Task default_and_named_r2_stores_resolve_and_expose_presigned()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(_ConfigureR2);
            blobs.AddNamed("images", instance => instance.UseCloudflareR2(_ConfigureR2));
            blobs.AddNamed("docs", instance => instance.UseCloudflareR2(_ConfigureR2));
        });
        await using var sp = services.BuildServiceProvider();

        // when
        var defaultStorage = sp.GetService<IBlobStorage>();
        var provider = sp.GetRequiredService<IBlobStorageProvider>();
        var images = provider.GetStorage("images");
        var docs = provider.GetStorage("docs");

        // then
        defaultStorage.Should().NotBeNull();
        defaultStorage.Should().BeAssignableTo<IPresignedUrlBlobStorage>();
        sp.GetService<IPresignedUrlBlobStorage>().Should().BeNull();
        images.Should().NotBeSameAs(docs);
        sp.GetRequiredKeyedService<IBlobStorage>("images").Should().BeSameAs(images);
        images.Should().BeAssignableTo<IPresignedUrlBlobStorage>();
        sp.GetRequiredKeyedService<IPresignedUrlBlobStorage>("images").Should().BeSameAs(images);
    }

    [Fact]
    public async Task r2_forced_defaults_are_isolated_from_a_coexisting_aws_store()
    {
        // given — an R2 named store and an AWS named store side by side
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.AddNamed("r2store", instance => instance.UseCloudflareR2(_ConfigureR2));
            blobs.AddNamed(
                "local",
                instance =>
                    instance.UseCloudflareR2(options =>
                    {
                        _ConfigureR2(options);
                        options.EndpointUrl = "http://[::1]:9000";
                    })
            );
            blobs.AddNamed("awsstore", instance => instance.UseS3(options => options.DisablePayloadSigning = false));
        });
        await using var sp = services.BuildServiceProvider();
        var monitor = sp.GetRequiredService<IOptionsMonitor<S3BlobStorageOptions>>();

        // then — R2 forces DisablePayloadSigning on its own named options; the AWS store keeps its own value
        monitor.Get("r2store").DisablePayloadSigning.Should().BeTrue();
        monitor.Get("local").DisablePayloadSigning.Should().BeFalse();
        monitor.Get("awsstore").DisablePayloadSigning.Should().BeFalse();

        // and — a named-only (no default) setup leaks no unkeyed presigned alias
        sp.GetService<IPresignedUrlBlobStorage>().Should().BeNull();
    }

    [Fact]
    public async Task default_and_named_r2_stores_send_no_source_preconditions()
    {
        // given: R2 documents neither x-amz-copy-source-if-match on UploadPartCopy nor If-Match on DeleteObject.
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(_ConfigureR2);
            blobs.AddNamed("images", instance => instance.UseCloudflareR2(_ConfigureR2));
        });
        await using var sp = services.BuildServiceProvider();

        // when
        var defaultStorage = (S3BlobStorage)sp.GetRequiredService<IBlobStorage>();
        var named = (S3BlobStorage)sp.GetRequiredService<IBlobStorageProvider>().GetStorage("images");

        // then: both R2 stores copy and move without the conditional headers.
        defaultStorage.SupportsSourcePreconditions.Should().BeFalse();
        named.SupportsSourcePreconditions.Should().BeFalse();
    }

    [Fact]
    public async Task default_r2_does_not_mutate_unnamed_or_named_aws_options()
    {
        // given — R2 as the DEFAULT store, plus a named AWS store
        const string collidingName = "__headless_blobs_r2_default";

        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(_ConfigureR2);
            blobs.AddNamed(collidingName, instance => instance.UseS3(options => { }));
        });
        await using var sp = services.BuildServiceProvider();
        var monitor = sp.GetRequiredService<IOptionsMonitor<S3BlobStorageOptions>>();

        // then — the default R2 store uses a private options snapshot, so neither the shared unnamed
        // S3BlobStorageOptions nor an internal-looking named AWS store inherits R2's DisablePayloadSigning = true.
        sp.GetRequiredService<IOptions<S3BlobStorageOptions>>().Value.DisablePayloadSigning.Should().BeFalse();
        monitor.Get(collidingName).DisablePayloadSigning.Should().BeFalse();
    }

    [Fact]
    public async Task r2_registers_no_container_manager_capability()
    {
        // given — R2's object-scoped tokens cannot manage buckets, so the provider deliberately registers no
        // IBlobContainerManager (unlike AWS). Because the capability is DI-resolved (not cast from IBlobStorage),
        // omitting the registration makes it honestly resolve to null for both default and named instances.
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(_ConfigureR2);
            blobs.AddNamed("images", instance => instance.UseCloudflareR2(_ConfigureR2));
        });
        await using var sp = services.BuildServiceProvider();

        // then
        sp.GetService<IBlobContainerManager>().Should().BeNull();
        sp.GetKeyedService<IBlobContainerManager>("images").Should().BeNull();
    }
}
