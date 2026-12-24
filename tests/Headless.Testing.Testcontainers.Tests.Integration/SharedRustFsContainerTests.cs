// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Xunit;

namespace Tests;

public sealed class SharedRustFsContainerTests : TestBase
{
    [Fact]
    public async Task should_share_one_rustfs_container_across_opt_in_fixtures_and_isolate_them_by_bucket()
    {
        if (!SharedTestContainers.IsEnabled)
        {
            return;
        }

        var expectedName = SharedTestContainers.ContainerName("rustfs", TestImages.RustFs, string.Empty);

        var first = new SharedRustFsFixture();
        var second = new SharedRustFsFixture();

        await ((IAsyncLifetime)first).InitializeAsync();
        await ((IAsyncLifetime)second).InitializeAsync();

        first.Container.Name.TrimStart('/').Should().Be(expectedName);
        second.Container.Name.TrimStart('/').Should().Be(expectedName);
        first.Container.Id.Should().Be(second.Container.Id);
        first.KeyPrefix.Should().NotBe(second.KeyPrefix);

        var firstBucket = $"{first.KeyPrefix}-blobs";
        var secondBucket = $"{second.KeyPrefix}-blobs";
        await _S3Async(first, "PUT", firstBucket);
        await _S3Async(second, "PUT", secondBucket);

        // Disposing the first fixture must leave the shared container running, and the second's bucket intact.
        await _S3Async(first, "DELETE", firstBucket);
        await first.DisposeAsync();

        var listing = await _S3Async(second, "GET", string.Empty);
        listing.Should().Contain($"<Name>{secondBucket}</Name>").And.NotContain($"<Name>{firstBucket}</Name>");
        await second.PortCheck.VerifyAsync(second.Container, allowRestart: false, AbortToken);

        await _S3Async(second, "DELETE", secondBucket);
        await second.DisposeAsync();
    }

    [Fact]
    public async Task should_give_each_default_rustfs_fixture_a_private_container_that_no_run_can_attach_to()
    {
        await using var first = new HeadlessRustFsFixture();
        await using var second = new HeadlessRustFsFixture();

        await Task.WhenAll(
            ((IAsyncLifetime)first).InitializeAsync().AsTask(),
            ((IAsyncLifetime)second).InitializeAsync().AsTask()
        );

        first.Container.Id.Should().NotBe(second.Container.Id);
        first.Container.Name.Should().NotBe(second.Container.Name);

        first.Container.Name.TrimStart('/').Should().NotStartWith("headless-testing-");
        second.Container.Name.TrimStart('/').Should().NotStartWith("headless-testing-");

        // A private server starts with no bucket another fixture made.
        var bucket = $"{first.KeyPrefix}-blobs";
        await _S3Async(first, "PUT", bucket);

        (await _S3Async(first, "GET", string.Empty)).Should().Contain($"<Name>{bucket}</Name>");
        (await _S3Async(second, "GET", string.Empty)).Should().NotContain($"<Name>{bucket}</Name>");
    }

    [Fact]
    public async Task should_refuse_a_shared_rustfs_fixture_that_overrides_configure()
    {
        await using var fixture = new SharedConfiguredRustFsFixture();

        var act = async () => await ((IAsyncLifetime)fixture).InitializeAsync();

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*SharedConfiguredRustFsFixture overrides Configure*ShareContainer*RustFS server*");
    }

    // The server's S3 API, called with curl inside the container so the test needs no S3 client package.
    private async Task<string> _S3Async(HeadlessRustFsFixture fixture, string method, string path)
    {
        var result = await fixture.Container.ExecAsync(
            [
                "curl",
                "-fsS",
                "-X",
                method,
                "--aws-sigv4",
                "aws:amz:us-east-1:s3",
                "--user",
                $"{HeadlessRustFsFixture.AccessKey}:{HeadlessRustFsFixture.SecretKey}",
                $"http://127.0.0.1:{HeadlessRustFsFixture.RustFsPort}/{path}",
            ],
            AbortToken
        );

        result.ExitCode.Should().Be(0, "{0} /{1} failed: {2}", method, path, result.Stderr);

        return result.Stdout;
    }

    private sealed class SharedRustFsFixture : HeadlessRustFsFixture
    {
        protected override bool ShareContainer => true;
    }

    private sealed class SharedConfiguredRustFsFixture : HeadlessRustFsFixture
    {
        protected override bool ShareContainer => true;

        protected override ContainerBuilder Configure()
        {
            return base.Configure();
        }
    }
}
