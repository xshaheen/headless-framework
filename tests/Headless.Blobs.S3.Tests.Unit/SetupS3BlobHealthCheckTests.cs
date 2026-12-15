// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs;
using Headless.Blobs.S3;
using Headless.Hosting;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;

namespace Tests;

/// <summary>
/// Covers the readiness check <c>UseS3</c> and <c>UseS3Compatible</c> contribute: its names and tag, the probe it
/// sends on the store's own client, and how a failing probe reports. The client is a substitute, so no S3 I/O runs.
/// </summary>
public sealed class SetupS3BlobHealthCheckTests : TestBase
{
    private const string _HttpsUrl = "https://s3.example.test:9000";

    private static ServiceCollection _CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.TryAddSingleton<IMimeTypeProvider, MimeTypeProvider>();

        return services;
    }

    private static IAmazonS3 _HealthyClient()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListBucketsAsync(Arg.Any<ListBucketsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListBucketsResponse { HttpStatusCode = HttpStatusCode.OK });
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });

        return s3;
    }

    [Fact]
    public async Task should_list_one_bucket_page_on_the_store_client_when_no_container_is_configured()
    {
        // given
        var s3 = _HealthyClient();
        ListBucketsRequest? probe = null;
        s3.ListBucketsAsync(Arg.Do<ListBucketsRequest>(r => probe = r), Arg.Any<CancellationToken>())
            .Returns(new ListBucketsResponse { HttpStatusCode = HttpStatusCode.OK });

        var services = _CreateServices();
        services.AddSingleton(_ => new S3BlobClient(s3, new S3BlobNamingNormalizer()));
        var applicationClient = Substitute.For<IAmazonS3>();
        services.AddSingleton(applicationClient);
        services.AddHeadlessBlobs(blobs => blobs.UseS3(_ => { }));

        await using (var provider = services.BuildServiceProvider())
        {
            // when
            var storage = provider.GetRequiredService<IBlobStorage>();
            await provider.GetRequiredService<IBlobContainerManager>().EnsureContainerAsync("assets", AbortToken);
            var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

            // then
            storage.Should().NotBeNull();
            provider.GetRequiredService<IAmazonS3>().Should().BeSameAs(applicationClient);
            provider.GetRequiredService<S3BlobClient>().Client.Should().BeSameAs(s3);
            await s3.Received(1).PutBucketAsync(Arg.Is<PutBucketRequest>(r => r.BucketName == "assets"), AbortToken);
            report.Entries["blobs-s3"].Status.Should().Be(HealthStatus.Healthy);
            report.Entries["blobs-s3"].Tags.Should().Contain(HeadlessHealthCheckTags.Blobs);
            probe.Should().NotBeNull();
            probe!.MaxBuckets.Should().Be(1);
            await s3.DidNotReceive().ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>());
        }

        // The storage and the check share one client, which the holder disposes once with the container.
        s3.Received(1).Dispose();
    }

    [Fact]
    public async Task should_list_one_key_of_the_normalized_bucket_when_a_container_is_configured()
    {
        // given
        var s3 = _HealthyClient();
        ListObjectsV2Request? probe = null;
        s3.ListObjectsV2Async(Arg.Do<ListObjectsV2Request>(r => probe = r), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });

        var services = _CreateServices();
        services.AddKeyedSingleton("media", (_, _) => new S3BlobClient(s3, new S3BlobNamingNormalizer()));
        services.AddHeadlessBlobs(blobs =>
            blobs.AddNamed(
                "media",
                instance =>
                    instance.UseS3Compatible(
                        _HttpsUrl,
                        "access",
                        "secret",
                        options => options.HealthCheckContainerName = "My.Bucket"
                    )
            )
        );

        await using var provider = services.BuildServiceProvider();

        // when
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then
        report.Entries["blobs-s3-media"].Status.Should().Be(HealthStatus.Healthy);
        probe.Should().NotBeNull();
        probe!.BucketName.Should().Be("my.bucket");
        probe.MaxKeys.Should().Be(1);
        await s3.DidNotReceive().ListBucketsAsync(Arg.Any<ListBucketsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_report_unhealthy_with_fixed_text_when_the_probe_throws()
    {
        // given
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("Access Denied"));

        var services = _CreateServices();
        services.AddKeyedSingleton("archive", (_, _) => new S3BlobClient(s3, new S3BlobNamingNormalizer()));
        services.AddHeadlessBlobs(blobs =>
            blobs.AddNamed(
                "archive",
                instance => instance.UseS3(options => options.HealthCheckContainerName = "archive-bucket")
            )
        );

        await using var provider = services.BuildServiceProvider();

        // when
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then
        var entry = report.Entries["blobs-s3-archive"];
        entry.Status.Should().Be(HealthStatus.Unhealthy);
        entry.Description.Should().Be("The 'blobs-s3-archive' dependency probe failed.");
        entry.Exception.Should().BeOfType<AmazonS3Exception>();
    }

    [Fact]
    public async Task should_register_one_check_per_store_for_s3_and_s3_compatible()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseS3Compatible(_HttpsUrl, "access", "secret");
            blobs.AddNamed("media", instance => instance.UseS3(_ => { }));
        });

        await using var provider = services.BuildServiceProvider();

        // when
        var names = provider
            .GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Select(r => r.Name)
            .Where(n => n.StartsWith("blobs-", StringComparison.Ordinal));

        // then
        names.Should().BeEquivalentTo("blobs-s3", "blobs-s3-media");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../assets")]
    public void should_reject_an_invalid_health_check_container_name(string containerName)
    {
        // given
        var s3Options = new S3BlobStorageOptions { HealthCheckContainerName = containerName };
        var compatibleOptions = new S3CompatibleBlobStorageOptions
        {
            ServiceUrl = _HttpsUrl,
            AccessKeyId = "access",
            SecretAccessKey = "secret",
            HealthCheckContainerName = containerName,
        };

        // when
        var s3Result = new S3BlobStorageOptionsValidator().Validate(s3Options);
        var compatibleResult = new S3CompatibleBlobStorageOptionsValidator().Validate(compatibleOptions);

        // then
        s3Result.IsValid.Should().BeFalse();
        compatibleResult.IsValid.Should().BeFalse();
    }
}
