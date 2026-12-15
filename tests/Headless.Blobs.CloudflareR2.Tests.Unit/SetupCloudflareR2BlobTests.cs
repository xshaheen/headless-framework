// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs;
using Headless.Blobs.CloudflareR2;
using Headless.Blobs.S3;
using Headless.Hosting;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;

namespace Tests;

/// <summary>
/// Verifies <c>AddHeadlessBlobs(blobs =&gt; blobs.UseCloudflareR2(…))</c> default and named registrations:
/// options binding, validation, honest <see cref="IPublicUrlBlobStorage"/> advertisement, <c>CacheControl</c>
/// propagation, standalone <see cref="TimeProvider"/> registration, per-store <see cref="S3BlobClient"/>
/// isolation, and conditional readiness health check registration and probing. No network I/O is performed.
/// </summary>
public sealed class SetupCloudflareR2BlobTests : TestBase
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
        options.AccountId = "acc123";
        options.AccessKeyId = "key";
        options.SecretAccessKey = "secret";
    }

    [Fact]
    public async Task default_r2_store_resolves_as_presigned_capable_blob_storage()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs => blobs.UseCloudflareR2(_ConfigureR2));

        // S3BlobStorage is IAsyncDisposable, so the provider must be disposed asynchronously once resolved.
        await using var sp = services.BuildServiceProvider();

        // when
        var storage = sp.GetRequiredService<IBlobStorage>();

        // then — the reused AWS engine implements IPresignedUrlBlobStorage, but no global alias is registered,
        // and without PublicContainerBaseUrls it does not advertise IPublicUrlBlobStorage.
        storage.Should().BeAssignableTo<IPresignedUrlBlobStorage>();
        storage.Should().NotBeAssignableTo<IPublicUrlBlobStorage>();
        sp.GetService<IPresignedUrlBlobStorage>().Should().BeNull();
    }

    [Fact]
    public void binds_options_from_configuration_section()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["R2:AccountId"] = "acc123",
                    ["R2:AccessKeyId"] = "key",
                    ["R2:SecretAccessKey"] = "secret",
                }
            )
            .Build();

        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs => blobs.UseCloudflareR2(configuration.GetSection("R2")));

        using var sp = services.BuildServiceProvider();

        // then
        sp.GetRequiredService<IOptions<R2BlobStorageOptions>>().Value.AccountId.Should().Be("acc123");
    }

    [Fact]
    public void invalid_options_fail_validation()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseCloudflareR2(options =>
            {
                options.AccountId = "";
                options.AccessKeyId = "";
                options.SecretAccessKey = "";
            })
        );

        using var sp = services.BuildServiceProvider();

        // when
        var act = () => sp.GetRequiredService<IOptions<R2BlobStorageOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task store_with_public_container_base_urls_resolves_mapped_containers_and_returns_null_for_unmapped()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseCloudflareR2(options =>
            {
                _ConfigureR2(options);
                options.PublicContainerBaseUrls["assets"] = "https://cdn.example.com/media";
            })
        );

        await using var sp = services.BuildServiceProvider();

        // when
        var storage = sp.GetRequiredService<IBlobStorage>();

        // then
        storage.Should().BeAssignableTo<IPublicUrlBlobStorage>();
        var publicStorage = (IPublicUrlBlobStorage)storage;

        publicStorage
            .GetPublicUrl(new BlobLocation("assets", "acme", "hero image#1.png"))!
            .AbsoluteUri.Should()
            .Be("https://cdn.example.com/media/acme/hero%20image%231.png");
        publicStorage.GetPublicUrl(new BlobLocation("private", "doc.pdf")).Should().BeNull();
    }

    [Fact]
    public async Task standalone_named_r2_store_resolves_without_pre_registered_time_provider()
    {
        // given — no TimeProvider registered in DI by the caller
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs => blobs.AddNamed("media", instance => instance.UseCloudflareR2(_ConfigureR2)));

        await using var sp = services.BuildServiceProvider();

        // when
        var storage = sp.GetRequiredService<IBlobStorageProvider>().GetStorage("media");

        // then
        storage.Should().NotBeNull();
        storage.Should().BeAssignableTo<IPresignedUrlBlobStorage>();
        storage.Should().NotBeAssignableTo<IPublicUrlBlobStorage>();
    }

    [Fact]
    public async Task named_r2_stores_keep_isolated_client_holders_public_urls_and_health_checks()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.AddNamed(
                "a",
                instance =>
                    instance.UseCloudflareR2(options =>
                    {
                        _ConfigureR2(options);
                        options.HealthCheckContainerName = "bucket-a";
                        options.PublicContainerBaseUrls["assets"] = "https://a.example.com";
                    })
            );
            blobs.AddNamed(
                "b",
                instance =>
                    instance.UseCloudflareR2(options =>
                    {
                        _ConfigureR2(options);
                        options.HealthCheckContainerName = "bucket-b";
                        options.EndpointUrl = "http://localhost:9000";
                    })
            );
        });

        await using var sp = services.BuildServiceProvider();

        // when
        var holderA = sp.GetRequiredKeyedService<S3BlobClient>("a");
        var holderB = sp.GetRequiredKeyedService<S3BlobClient>("b");
        var storageA = sp.GetRequiredService<IBlobStorageProvider>().GetStorage("a");
        var storageB = sp.GetRequiredService<IBlobStorageProvider>().GetStorage("b");
        var healthOptions = sp.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;

        // then
        holderA.Should().NotBeSameAs(holderB);
        holderA.Client.Should().NotBeSameAs(holderB.Client);
        holderA.Client.Config.AuthenticationRegion.Should().Be("auto");
        holderB.Client.Config.AuthenticationRegion.Should().Be("us-east-1");
        storageA.Should().BeAssignableTo<IPublicUrlBlobStorage>();
        storageB.Should().NotBeAssignableTo<IPublicUrlBlobStorage>();
        ((IPublicUrlBlobStorage)storageA)
            .GetPublicUrl(new BlobLocation("assets", "logo.png"))!
            .AbsoluteUri.Should()
            .Be("https://a.example.com/logo.png");
        healthOptions
            .Registrations.Select(r => r.Name)
            .Should()
            .Contain(["blobs-cloudflare-r2-a", "blobs-cloudflare-r2-b"]);
    }

    [Fact]
    public async Task health_check_omitted_when_health_check_container_name_is_null_across_all_overloads()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["R2:AccountId"] = "acc123",
                    ["R2:AccessKeyId"] = "key",
                    ["R2:SecretAccessKey"] = "secret",
                }
            )
            .Build();

        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(_ConfigureR2);
            blobs.AddNamed("from-sp", instance => instance.UseCloudflareR2((options, _) => _ConfigureR2(options)));
            blobs.AddNamed("from-config", instance => instance.UseCloudflareR2(config.GetSection("R2")));
        });

        await using var sp = services.BuildServiceProvider();
        var registrations = sp.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        registrations.Should().NotContain(r => r.Name.StartsWith("blobs-cloudflare-r2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task health_check_registered_across_action_service_provider_and_configuration_overloads()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["R2:AccountId"] = "acc123",
                    ["R2:AccessKeyId"] = "key",
                    ["R2:SecretAccessKey"] = "secret",
                    ["R2:HealthCheckContainerName"] = "cfg-bucket",
                }
            )
            .Build();

        var services = _CreateServices();
        services.AddSingleton("sp-bucket");
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(options =>
            {
                _ConfigureR2(options);
                options.HealthCheckContainerName = "default-bucket";
            });
            blobs.AddNamed(
                "from-sp",
                instance =>
                    instance.UseCloudflareR2(
                        (options, sp) =>
                        {
                            _ConfigureR2(options);
                            options.HealthCheckContainerName = sp.GetRequiredService<string>();
                        }
                    )
            );
            blobs.AddNamed("from-config", instance => instance.UseCloudflareR2(config.GetSection("R2")));
        });

        await using var sp = services.BuildServiceProvider();
        var registrations = sp.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        registrations
            .Select(r => r.Name)
            .Should()
            .Contain(["blobs-cloudflare-r2", "blobs-cloudflare-r2-from-sp", "blobs-cloudflare-r2-from-config"]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://localhost:9000", true)]
    [InlineData("http://localhost:9000", false)]
    [InlineData("http://127.0.0.1:9000", false)]
    public async Task health_check_and_upload_share_the_store_client_with_endpoint_specific_signing(
        string? endpoint,
        bool unsigned
    )
    {
        // given
        var mockS3 = Substitute.For<IAmazonS3>();
        mockS3.Config.ServiceURL.Returns(endpoint);
        ListObjectsV2Request? capturedProbe = null;
        PutObjectRequest? capturedUpload = null;

        mockS3
            .ListObjectsV2Async(Arg.Do<ListObjectsV2Request>(r => capturedProbe = r), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { HttpStatusCode = HttpStatusCode.OK });
        mockS3
            .PutObjectAsync(Arg.Do<PutObjectRequest>(r => capturedUpload = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var services = _CreateServices();
        services.AddSingleton(_ => new S3BlobClient(mockS3, new R2BlobNamingNormalizer()));
        services.AddHeadlessBlobs(blobs =>
            blobs.UseCloudflareR2(options =>
            {
                _ConfigureR2(options);
                options.HealthCheckContainerName = "My.Bucket";
                options.EndpointUrl = endpoint;
                options.CacheControl = null;
            })
        );

        await using (var sp = services.BuildServiceProvider())
        {
            // when
            var storage = sp.GetRequiredService<IBlobStorage>();
            await using var stream = new MemoryStream("hi"u8.ToArray());
            await storage.UploadAsync(new BlobLocation("My.Bucket", "a.txt"), stream, cancellationToken: AbortToken);

            var report = await sp.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

            // then
            report.Entries["blobs-cloudflare-r2"].Status.Should().Be(HealthStatus.Healthy);
            report.Entries["blobs-cloudflare-r2"].Tags.Should().Contain(HeadlessHealthCheckTags.Blobs);

            capturedProbe.Should().NotBeNull();
            capturedProbe!.BucketName.Should().Be("mybucket");
            capturedProbe.MaxKeys.Should().Be(1);

            capturedUpload.Should().NotBeNull();
            capturedUpload!.Headers.CacheControl.Should().BeNull();
            capturedUpload.DisablePayloadSigning.Should().Be(unsigned);
            capturedUpload.UseChunkEncoding.Should().BeFalse();
            sp.GetRequiredService<S3BlobClient>().Client.Should().BeSameAs(mockS3);
        }

        // Single container-managed disposal through S3BlobClient (S3BlobStorage has OwnsClient = false).
        mockS3.Received(1).Dispose();
    }

    [Fact]
    public async Task health_check_reports_unhealthy_when_list_objects_throws()
    {
        // given
        var mockS3 = Substitute.For<IAmazonS3>();
        mockS3
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("AccessDenied"));

        var services = _CreateServices();
        services.AddKeyedSingleton("broken", (_, _) => new S3BlobClient(mockS3, new R2BlobNamingNormalizer()));
        services.AddHeadlessBlobs(blobs =>
            blobs.AddNamed(
                "broken",
                instance =>
                    instance.UseCloudflareR2(options =>
                    {
                        _ConfigureR2(options);
                        options.HealthCheckContainerName = "missing-bucket";
                    })
            )
        );

        await using var sp = services.BuildServiceProvider();

        // when
        var report = await sp.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then
        report.Entries["blobs-cloudflare-r2-broken"].Status.Should().Be(HealthStatus.Unhealthy);
        report.Entries["blobs-cloudflare-r2-broken"].Tags.Should().Contain(HeadlessHealthCheckTags.Blobs);
    }

    [Fact]
    public async Task null_health_check_container_preserves_application_owned_check_registered_before_or_after()
    {
        // given — app registers its own check BEFORE default store and AFTER named store, both with null HealthCheckContainerName.
        var services = _CreateServices();
        services.AddHealthChecks().AddCheck("blobs-cloudflare-r2", () => HealthCheckResult.Degraded("app-before"));

        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(_ConfigureR2);
            blobs.AddNamed("custom", instance => instance.UseCloudflareR2(_ConfigureR2));
        });

        services
            .AddHealthChecks()
            .AddCheck("blobs-cloudflare-r2-custom", () => HealthCheckResult.Degraded("app-after"));

        await using var sp = services.BuildServiceProvider();

        // when
        var report = await sp.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then — both application-owned checks survive pruning untouched.
        report.Entries.Should().ContainKey("blobs-cloudflare-r2");
        report.Entries["blobs-cloudflare-r2"].Description.Should().Be("app-before");
        report.Entries.Should().ContainKey("blobs-cloudflare-r2-custom");
        report.Entries["blobs-cloudflare-r2-custom"].Description.Should().Be("app-after");
    }

    [Fact]
    public async Task named_r2_store_resolving_all_keyed_services_disposes_shared_client_once()
    {
        // given
        var mockS3 = Substitute.For<IAmazonS3>();
        var services = _CreateServices();
        services.AddKeyedSingleton("media", (_, _) => new S3BlobClient(mockS3, new R2BlobNamingNormalizer()));
        services.AddHeadlessBlobs(blobs =>
            blobs.AddNamed(
                "media",
                instance =>
                    instance.UseCloudflareR2(options =>
                    {
                        _ConfigureR2(options);
                        options.PublicContainerBaseUrls["my.assets"] = "https://cdn.example.com/media";
                    })
            )
        );

        await using (var sp = services.BuildServiceProvider())
        {
            // when — resolve every keyed view of the named store
            var storage = sp.GetRequiredKeyedService<IBlobStorage>("media");
            var presigned = sp.GetRequiredKeyedService<IPresignedUrlBlobStorage>("media");
            var holder = sp.GetRequiredKeyedService<S3BlobClient>("media");

            // then — same underlying store, R2 normalizer strips dots in PublicContainerBaseUrls
            presigned.Should().BeSameAs(storage);
            holder.Client.Should().BeSameAs(mockS3);
            storage.Should().BeAssignableTo<IPublicUrlBlobStorage>();
            ((IPublicUrlBlobStorage)storage)
                .GetPublicUrl(new BlobLocation("myassets", "logo.png"))!
                .AbsoluteUri.Should()
                .Be("https://cdn.example.com/media/logo.png");
        }

        // Single container-managed disposal through keyed S3BlobClient.
        mockS3.Received(1).Dispose();
    }

    [Fact]
    public async Task health_check_probe_returns_healthy_without_s3_call_when_container_cleared_at_runtime()
    {
        // given — start with HealthCheckContainerName set so the check stays registered, then clear it dynamically
        var mockS3 = Substitute.For<IAmazonS3>();
        var currentOptions = new R2BlobStorageOptions
        {
            AccountId = "acc123",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            HealthCheckContainerName = "probe-bucket",
        };
        var monitor = Substitute.For<IOptionsMonitor<R2BlobStorageOptions>>();
        monitor.Get(Options.DefaultName).Returns(_ => currentOptions);

        var services = _CreateServices();
        services.AddSingleton(_ => new S3BlobClient(mockS3, new R2BlobNamingNormalizer()));
        services.AddHeadlessBlobs(blobs => blobs.UseCloudflareR2(_ConfigureR2));
        services.Replace(ServiceDescriptor.Singleton(monitor));

        await using var sp = services.BuildServiceProvider();
        var healthCheckService = sp.GetRequiredService<HealthCheckService>();

        // Force HealthCheckServiceOptions build while HealthCheckContainerName is non-null, then clear it.
        var registrations = sp.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;
        registrations.Should().Contain(r => r.Name == "blobs-cloudflare-r2");
        currentOptions.HealthCheckContainerName = "   ";

        // when
        var report = await healthCheckService.CheckHealthAsync(AbortToken);

        // then
        report.Entries["blobs-cloudflare-r2"].Status.Should().Be(HealthStatus.Healthy);
        await mockS3
            .DidNotReceiveWithAnyArgs()
            .ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>());
    }
}
