// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs;
using Headless.Blobs.S3;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute.ExceptionExtensions;

namespace Tests;

public sealed class S3BucketProvisionerTests : TestBase
{
    private readonly IAmazonS3 _client = Substitute.For<IAmazonS3>();

    private ServiceProvider _BuildProvider(
        string? endpoint,
        bool createOnLoopback,
        Func<IAmazonS3, string, CancellationToken, Task>? configureOnLoopback = null
    )
    {
        _client.Config.ServiceURL.Returns(endpoint);
        var services = new ServiceCollection();
        services.AddSingleton(_ => new S3BlobClient(_client, new S3BlobNamingNormalizer()));
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.AddS3BucketProvisioner(
                "My.Assets",
                createOnLoopback: createOnLoopback,
                configureOnLoopback: configureOnLoopback
            );
            blobs.UseS3(_ => { });
        });

        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://account.r2.cloudflarestorage.com")]
    [InlineData("http://localhost.example.org:9000")]
    public async Task should_only_probe_the_selected_bucket_on_remote_endpoints(string? endpoint)
    {
        await using var provider = _BuildProvider(endpoint, true, (_, _, _) => throw new InvalidOperationException());
        var resource = provider.GetRequiredService<IResourceProvisioner>();

        await resource.ProvisionAsync(AbortToken);

        resource.CanDelete.Should().BeFalse();
        resource.CanPurge.Should().BeFalse();
        resource.StartupCheck.Should().Be(ResourceStartupCheck.GateReadiness);
        await _client
            .Received(1)
            .ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.BucketName == "my.assets" && r.MaxKeys == 1),
                AbortToken
            );
        await _client.DidNotReceive().ListBucketsAsync(Arg.Any<ListBucketsRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("https://account.r2.cloudflarestorage.com", true, HttpStatusCode.NotFound)]
    [InlineData("http://localhost:9000", false, HttpStatusCode.NotFound)]
    [InlineData("http://localhost:9000", true, HttpStatusCode.Forbidden)]
    public async Task should_report_missing_or_denied_without_creating(
        string endpoint,
        bool create,
        HttpStatusCode code
    )
    {
        var error = new AmazonS3Exception("probe failed") { StatusCode = code };
        _client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), AbortToken).ThrowsAsync(error);
        await using var provider = _BuildProvider(endpoint, create);
        var resource = provider.GetRequiredService<IResourceProvisioner>();

        Func<Task> provision = () => resource.ProvisionAsync(AbortToken);
        var failure = await provision.Should().ThrowAsync<ResourceProvisioningException>();

        failure.Which.InnerException.Should().BeSameAs(error);
        await _client.DidNotReceive().PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_retry_local_configuration_after_a_partial_deploy_and_tolerate_concurrent_creation()
    {
        var missing = new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound };
        _client
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), AbortToken)
            .Returns(Task.FromException<ListObjectsV2Response>(missing), Task.FromResult(new ListObjectsV2Response()));
        _client
            .PutBucketAsync(Arg.Any<PutBucketRequest>(), AbortToken)
            .ThrowsAsync(new AmazonS3Exception("created concurrently") { ErrorCode = "BucketAlreadyOwnedByYou" });

        var attempts = 0;
        await using var provider = _BuildProvider(
            "http://[::1]:9000",
            true,
            (client, bucket, token) =>
            {
                client.Should().BeSameAs(_client);
                bucket.Should().Be("my.assets");
                token.Should().Be(AbortToken);
                return ++attempts == 1
                    ? Task.FromException(new AmazonS3Exception("policy failed"))
                    : Task.CompletedTask;
            }
        );
        var resource = provider.GetRequiredService<IResourceProvisioner>();

        Func<Task> provision = () => resource.ProvisionAsync(AbortToken);
        await provision.Should().ThrowAsync<AmazonS3Exception>().WithMessage("policy failed");
        await resource.ProvisionAsync(AbortToken);
        await resource.VerifyAsync(AbortToken);

        attempts.Should().Be(2);
        await _client
            .Received(1)
            .PutBucketAsync(Arg.Is<PutBucketRequest>(r => r.BucketName == "my.assets"), AbortToken);
    }

    [Fact]
    public async Task should_propagate_cancellation_without_attempting_creation()
    {
        var canceled = new CancellationToken(canceled: true);
        _client
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), canceled)
            .Returns(Task.FromCanceled<ListObjectsV2Response>(canceled));
        await using var provider = _BuildProvider("http://localhost:9000", true);
        var resource = provider.GetRequiredService<IResourceProvisioner>();

        Func<Task> provision = () => resource.ProvisionAsync(canceled);
        await provision.Should().ThrowAsync<OperationCanceledException>();
        await _client.DidNotReceive().PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
    }
}
