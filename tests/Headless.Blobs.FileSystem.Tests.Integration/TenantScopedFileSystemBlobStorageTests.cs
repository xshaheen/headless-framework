// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Runs the blob storage conformance suite against a FileSystem store wrapped by tenant scoping, proving the wrapper
/// keeps the whole <see cref="IBlobStorage"/> contract while every blob lands under the tenant's path prefix.
/// </summary>
public sealed class TenantScopedFileSystemBlobStorageTests : BlobStorageTestsBase
{
    private const string _Tenant = "tenant-a";

    private readonly string _baseDirectoryPath = Directory.CreateTempSubdirectory().FullName;
    private readonly List<ServiceProvider> _providers = [];

    protected override IBlobStorage GetStorage()
    {
        return _Build(_Tenant).GetRequiredService<IBlobStorage>();
    }

    // The path-prefix strategy shares containers between tenants, so container lifecycle stays unscoped.
    protected override IBlobContainerManager GetContainerManager()
    {
        return _Build(_Tenant).GetRequiredService<IBlobContainerManager>();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        Directory.Delete(_baseDirectoryPath, recursive: true);
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_keep_tenants_apart_on_one_physical_store()
    {
        // given
        var location = new BlobLocation(ContainerName, "avatars/1.png");
        await GetContainerManager().EnsureContainerAsync(ContainerName, AbortToken);
        var tenantA = _Build("tenant-a").GetRequiredService<IBlobStorage>();
        var tenantB = _Build("tenant-b").GetRequiredService<IBlobStorage>();

        await tenantA.UploadContentAsync(location, "a", AbortToken);
        await tenantB.UploadContentAsync(location, "b", AbortToken);

        // when
        var deletedByA = await tenantA.DeleteAllAsync(new BlobQuery(ContainerName), AbortToken);

        // then
        deletedByA.Should().Be(1);
        (await tenantA.ExistsAsync(location, AbortToken)).Should().BeFalse();
        (await tenantB.GetBlobContentAsync(location, AbortToken)).Should().Be("b");
        (await tenantB.GetBlobsListAsync(new BlobQuery(ContainerName), cancellationToken: AbortToken))
            .Select(blob => blob.BlobKey)
            .Should()
            .Equal("avatars/1.png");
        File.Exists(Path.Combine(_baseDirectoryPath, ContainerName, "tenant-b", "avatars", "1.png")).Should().BeTrue();
    }

    [Fact]
    public async Task should_reach_the_physical_location_only_through_the_unscoped_store()
    {
        // given
        var provider = _Build(_Tenant);
        var storage = provider.GetRequiredService<IBlobStorage>();
        await GetContainerManager().EnsureContainerAsync(ContainerName, AbortToken);
        await storage.UploadContentAsync(new BlobLocation(ContainerName, "1.txt"), "scoped", AbortToken);

        // when
        var physical = await ((IScopedBlobStorage)storage).Unscoped.GetBlobContentAsync(
            new BlobLocation(ContainerName, $"{_Tenant}/1.txt"),
            AbortToken
        );

        // then
        physical.Should().Be("scoped");
    }

    #region List / Round-trip

    [Fact]
    public async Task should_require_a_stable_logical_container_segment()
    {
        var provider = _Build(_Tenant, TenantBlobScopingStrategy.ContainerPerTenant);
        var manager = provider.GetRequiredService<IBlobContainerManager>();
        await manager.EnsureContainerAsync(_Tenant, AbortToken);
        var storage = provider.GetRequiredService<IBlobStorage>();
        var stable = new BlobLocation("daily2026", "report.txt");
        await storage.UploadContentAsync(stable, "sample", AbortToken);

        var upload = () =>
            storage.UploadContentAsync(new BlobLocation("daily:2026", "other.txt"), "sample", AbortToken).AsTask();

        await upload.Should().ThrowAsync<ArgumentException>();
        (await storage.GetBlobContentAsync(stable, AbortToken)).Should().Be("sample");
        (await storage.GetBlobsListAsync(new BlobQuery(stable.Container), cancellationToken: AbortToken))
            .Should()
            .ContainSingle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("archive")]
    public async Task should_require_a_stable_logical_container_segment_through_a_decoration(string? store)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<ICurrentTenant>(new FixedCurrentTenant(_Tenant));
        builder.Services.AddHeadlessBlobs(blobs =>
        {
            if (store is null)
            {
                blobs.UseFileSystem(options => options.BaseDirectoryPath = _baseDirectoryPath);
            }
            else
            {
                blobs.AddNamed(
                    store,
                    instance => instance.UseFileSystem(options => options.BaseDirectoryPath = _baseDirectoryPath)
                );
            }
        });
        builder.Services.DecorateHeadlessBlobs(
            new BlobStorageDecoration(
                static (inner, _, _) =>
                {
                    var wrapper = Substitute.For<IBlobStorage>();
                    wrapper
                        .UploadAsync(
                            Arg.Any<BlobLocation>(),
                            Arg.Any<Stream>(),
                            Arg.Any<string?>(),
                            Arg.Any<IReadOnlyDictionary<string, string>?>(),
                            Arg.Any<CancellationToken>()
                        )
                        .Returns(call =>
                            inner.UploadAsync(
                                call.Arg<BlobLocation>(),
                                call.Arg<Stream>(),
                                call.Arg<string?>(),
                                call.Arg<IReadOnlyDictionary<string, string>?>(),
                                call.Arg<CancellationToken>()
                            )
                        );
                    wrapper.DisposeAsync().Returns(_ => inner.DisposeAsync());

                    return wrapper;
                }
            )
        );
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Blobs(b =>
                b.ScopeByTenant(options => options.Strategy = TenantBlobScopingStrategy.ContainerPerTenant)
            )
        );

        await using var provider = builder.Services.BuildServiceProvider();
        var manager = provider.GetRequiredKeyedService<IBlobContainerManager>(store);
        await manager.EnsureContainerAsync(_Tenant, AbortToken);
        var storage = provider.GetRequiredKeyedService<IBlobStorage>(store);
        var stable = new BlobLocation("daily2026", "report.txt");
        await storage.UploadContentAsync(stable, "sample", AbortToken);

        var upload = () =>
            storage
                .UploadContentAsync(new BlobLocation("daily:2026", "report.txt"), "replacement", AbortToken)
                .AsTask();

        await upload.Should().ThrowAsync<ArgumentException>().WithParameterName("container");
        var physicalPath = Path.Combine(_baseDirectoryPath, _Tenant, stable.Container, stable.Path);
        (await File.ReadAllTextAsync(physicalPath, AbortToken)).Should().Be("sample");
    }

    #endregion

    #region Token Paging

    [Fact]
    public override Task token_paging_returns_every_key_once_in_ordinal_order_when_uploads_are_unsorted()
    {
        return base.token_paging_returns_every_key_once_in_ordinal_order_when_uploads_are_unsorted();
    }

    #endregion

    #region Bulk operations

    [Fact]
    public override Task bulk_delete_reports_per_entry_results()
    {
        return base.bulk_delete_reports_per_entry_results();
    }

    [Fact]
    public override Task bulk_delete_reports_each_blob_by_identity()
    {
        return base.bulk_delete_reports_each_blob_by_identity();
    }

    #endregion

    private ServiceProvider _Build(
        string tenantId,
        TenantBlobScopingStrategy strategy = TenantBlobScopingStrategy.PathPrefix
    )
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<ICurrentTenant>(new FixedCurrentTenant(tenantId));
        builder.Services.AddHeadlessBlobs(blobs =>
            blobs.UseFileSystem(options => options.BaseDirectoryPath = _baseDirectoryPath)
        );
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Blobs(b => b.ScopeByTenant(options => options.Strategy = strategy))
        );

        var provider = builder.Services.BuildServiceProvider();
        _providers.Add(provider);

        return provider;
    }

    /// <summary>A tenant fixed for the provider's lifetime, so the harness needs no ambient scope per test.</summary>
    private sealed class FixedCurrentTenant(string id) : ICurrentTenant
    {
        public bool IsAvailable => true;

        public string? Id => id;

        public string? Name => null;

        public IDisposable Change(string? id, string? name = null)
        {
            throw new NotSupportedException("The conformance tenant is fixed.");
        }
    }
}
