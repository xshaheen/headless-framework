// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Headless.Blobs;
using Headless.Blobs.Azure;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tests;

public sealed class SetupAzureBlobTests : TestBase
{
    private static ServiceCollection _CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.TryAddSingleton<IMimeTypeProvider, MimeTypeProvider>();

        return services;
    }

    private static BlobServiceClient _CreateHealthyClient(out List<string> probedContainers)
    {
        List<string> containers = [];
        probedContainers = containers;

        var containerClient = Substitute.For<BlobContainerClient>();
        containerClient
            .GetPropertiesAsync(Arg.Any<BlobRequestConditions?>(), Arg.Any<CancellationToken>())
            .Returns(
                Response.FromValue(
                    BlobsModelFactory.BlobContainerProperties(
                        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                        ETag.All
                    ),
                    Substitute.For<Response>()
                )
            );

        var serviceClient = Substitute.For<BlobServiceClient>();
        serviceClient
            .GetBlobContainerClient(Arg.Any<string>())
            .Returns(call =>
            {
                containers.Add(call.Arg<string>());

                return containerClient;
            });

        return serviceClient;
    }

    [Fact]
    public async Task default_store_invokes_client_factory_once_across_storage_container_manager_and_health_checks()
    {
        var calls = 0;
        var client = _CreateHealthyClient(out _);

        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseAzure(
                options => options.HealthCheckContainerName = "uploads",
                clientFactory: _ =>
                {
                    calls++;

                    return client;
                }
            )
        );

        await using var sp = services.BuildServiceProvider();

        var storage = sp.GetRequiredService<IBlobStorage>();
        var manager = sp.GetRequiredService<IBlobContainerManager>();
        var health = sp.GetRequiredService<HealthCheckService>();

        var first = await health.CheckHealthAsync(AbortToken);
        var second = await health.CheckHealthAsync(AbortToken);

        storage.Should().NotBeNull();
        manager.Should().NotBeNull();
        first.Entries["blobs-azure"].Status.Should().Be(HealthStatus.Healthy);
        second.Entries["blobs-azure"].Status.Should().Be(HealthStatus.Healthy);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task named_store_invokes_client_factory_once_across_storage_container_manager_and_health_checks()
    {
        var calls = 0;
        var client = _CreateHealthyClient(out _);

        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
            blobs.AddNamed("archive", instance =>
                instance.UseAzure(
                    options => options.HealthCheckContainerName = "archive",
                    clientFactory: _ =>
                    {
                        calls++;

                        return client;
                    }
                )
            )
        );

        await using var sp = services.BuildServiceProvider();

        var storage = sp.GetRequiredKeyedService<IBlobStorage>("archive");
        var presigned = sp.GetRequiredKeyedService<IPresignedUrlBlobStorage>("archive");
        var manager = sp.GetRequiredKeyedService<IBlobContainerManager>("archive");
        var health = sp.GetRequiredService<HealthCheckService>();

        var first = await health.CheckHealthAsync(AbortToken);
        var second = await health.CheckHealthAsync(AbortToken);

        storage.Should().NotBeNull();
        presigned.Should().BeSameAs(storage);
        manager.Should().NotBeNull();
        first.Entries["blobs-azure-archive"].Status.Should().Be(HealthStatus.Healthy);
        second.Entries["blobs-azure-archive"].Status.Should().Be(HealthStatus.Healthy);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task standalone_named_azure_store_resolves_without_pre_registered_time_provider()
    {
        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
            blobs.AddNamed("archive", instance =>
                instance.UseAzure(_ => { }, clientFactory: _ => Substitute.For<BlobServiceClient>())
            )
        );

        await using var sp = services.BuildServiceProvider();

        var storage = sp.GetRequiredService<IBlobStorageProvider>().GetStorage("archive");

        storage.Should().NotBeNull();
        storage.Should().BeAssignableTo<IPresignedUrlBlobStorage>();
    }

    [Theory]
    [InlineData("MyUploads", "myuploads")]
    [InlineData("ab", "ab0")]
    public async Task health_check_normalizes_configured_container_name(string configured, string expectedNormalized)
    {
        var client = _CreateHealthyClient(out var probedContainers);

        var services = _CreateServices();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseAzure(options => options.HealthCheckContainerName = configured, clientFactory: _ => client)
        );

        await using var sp = services.BuildServiceProvider();

        var report = await sp.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);

        report.Entries["blobs-azure"].Status.Should().Be(HealthStatus.Healthy);
        probedContainers.Should().Equal(expectedNormalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../assets")]
    [InlineData("bad\nname")]
    public void validator_rejects_invalid_health_check_container_name(string containerName)
    {
        var options = new AzureStorageOptions { HealthCheckContainerName = containerName };

        var result = new AzureStorageOptionsValidator().Validate(options);

        result.IsValid.Should().BeFalse();
    }
}
