// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Hosting;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tests;

/// <summary>
/// Runs the <c>UseS3Compatible</c> readiness check against a real RustFS server, with the credentials the store uses.
/// </summary>
[Collection<RustFsFixture>]
public sealed class S3CompatibleHealthCheckTests(RustFsFixture fixture) : TestBase
{
    [Fact]
    public async Task should_report_healthy_when_listing_buckets_and_probing_an_existing_bucket()
    {
        // given
        var bucket = "health-" + Guid.NewGuid().ToString("N")[..8];
        await using var provider = _BuildProvider(healthCheckContainer: bucket);
        await provider.GetRequiredKeyedService<IBlobContainerManager>("media").EnsureContainerAsync(bucket, AbortToken);

        // when
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then
        report.Entries["blobs-s3"].Status.Should().Be(HealthStatus.Healthy);
        report.Entries["blobs-s3"].Tags.Should().Contain(HeadlessHealthCheckTags.Blobs);
        report.Entries["blobs-s3-media"].Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task should_report_unhealthy_when_the_configured_bucket_is_missing()
    {
        // given
        await using var provider = _BuildProvider(healthCheckContainer: "missing-" + Guid.NewGuid().ToString("N")[..8]);

        // when
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then
        report.Entries["blobs-s3"].Status.Should().Be(HealthStatus.Healthy);
        report.Entries["blobs-s3-media"].Status.Should().Be(HealthStatus.Unhealthy);
        report.Entries["blobs-s3-media"].Description.Should().Be("The 'blobs-s3-media' dependency probe failed.");
    }

    [Fact]
    public async Task should_report_unhealthy_when_the_credentials_are_rejected()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseS3Compatible(
                fixture.ConnectionString,
                RustFsFixture.AccessKey,
                "wrong-secret",
                options => options.AllowInsecureHttp = true
            )
        );
        await using var provider = services.BuildServiceProvider();

        // when
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        // then
        report.Entries["blobs-s3"].Status.Should().Be(HealthStatus.Unhealthy);
    }

    private ServiceProvider _BuildProvider(string healthCheckContainer)
    {
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseS3Compatible(
                fixture.ConnectionString,
                RustFsFixture.AccessKey,
                RustFsFixture.SecretKey,
                options => options.AllowInsecureHttp = true
            );
            blobs.AddNamed(
                "media",
                instance =>
                    instance.UseS3Compatible(
                        fixture.ConnectionString,
                        RustFsFixture.AccessKey,
                        RustFsFixture.SecretKey,
                        options =>
                        {
                            options.AllowInsecureHttp = true;
                            options.HealthCheckContainerName = healthCheckContainer;
                        }
                    )
            );
        });

        return services.BuildServiceProvider();
    }

    private static ServiceCollection _CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.TryAddSingleton<IMimeTypeProvider, MimeTypeProvider>();

        return services;
    }
}
