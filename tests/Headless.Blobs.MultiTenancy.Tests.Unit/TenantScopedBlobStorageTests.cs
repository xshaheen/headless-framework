// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Behavior of the tenant-scoped blob storage wrapper, built through <c>tenancy.Blobs(b => b.ScopeByTenant())</c>.</summary>
public sealed class TenantScopedBlobStorageTests : TestBase
{
    private const string _Tenant = "acme";
    private static readonly BlobLocation _Avatar = new("avatars", "1.png");
    private static readonly BlobLocation _ScopedAvatar = new("avatars", "acme/1.png");

    private readonly IBlobStorage _inner = Substitute.For<IBlobStorage, IPresignedUrlBlobStorage>();
    private ServiceProvider? _provider;

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    #region Path prefix

    [Fact]
    public async Task should_prefix_the_path_with_the_tenant_when_uploading()
    {
        await using var content = new MemoryStream([1, 2, 3]);

        await _AsTenantAsync(s =>
            s.UploadAsync(_Avatar, content, contentType: "image/png", cancellationToken: AbortToken).AsTask()
        );

        await _inner.Received(1).UploadAsync(_ScopedAvatar, content, "image/png", null, AbortToken);
    }

    [Fact]
    public async Task should_scope_the_location_and_strip_the_file_name_when_downloading()
    {
        var stream = new MemoryStream([1]);
        await using var innerResult = new BlobDownloadResult(stream, "acme/1.png");
        _inner.OpenReadStreamAsync(_ScopedAvatar, AbortToken).Returns(innerResult);

        await using var result = await _AsTenantAsync(s => s.OpenReadStreamAsync(_Avatar, AbortToken).AsTask());

        result.Should().NotBeNull();
        result!.FileName.Should().Be("1.png");
        result.Stream.Should().BeSameAs(stream);
    }

    [Fact]
    public async Task should_return_null_when_the_scoped_blob_is_missing()
    {
        _inner.OpenReadStreamAsync(_ScopedAvatar, AbortToken).Returns((BlobDownloadResult?)null);

        await using var result = await _AsTenantAsync(s => s.OpenReadStreamAsync(_Avatar, AbortToken).AsTask());

        result.Should().BeNull();
    }

    [Fact]
    public async Task should_scope_the_location_when_checking_existence()
    {
        _inner.ExistsAsync(_ScopedAvatar, AbortToken).Returns(true);

        var exists = await _AsTenantAsync(s => s.ExistsAsync(_Avatar, AbortToken).AsTask());

        exists.Should().BeTrue();
    }

    [Fact]
    public async Task should_strip_the_tenant_from_the_key_when_reading_blob_info()
    {
        _inner.GetBlobInfoAsync(_ScopedAvatar, AbortToken).Returns(_Info("acme/1.png"));

        var info = await _AsTenantAsync(s => s.GetBlobInfoAsync(_Avatar, AbortToken).AsTask());

        info!.BlobKey.Should().Be("1.png");
        info.Size.Should().Be(10);
    }

    [Theory]
    [InlineData(null, "acme/")]
    [InlineData("2026/", "acme/2026/")]
    public async Task should_scope_the_prefix_and_strip_keys_when_listing(string? prefix, string scopedPrefix)
    {
        var query = new BlobQuery("avatars", prefix, pageSize: 7, continuationToken: "token", includeMetadata: true);
        BlobQuery? forwarded = null;
        _inner
            .ListAsync(Arg.Do<BlobQuery>(q => forwarded = q), AbortToken)
            .Returns(new BlobPage([_Info("acme/2026/a.png")], "next"));

        var page = await _AsTenantAsync(s => s.ListAsync(query, AbortToken).AsTask());

        forwarded.Should().Be(new BlobQuery("avatars", scopedPrefix, 7, "token", includeMetadata: true));
        page.Items.Select(i => i.BlobKey).Should().Equal("2026/a.png");
        page.ContinuationToken.Should().Be("next");
    }

    [Fact]
    public async Task should_refuse_a_listed_key_outside_the_tenant_prefix()
    {
        _inner.ListAsync(Arg.Any<BlobQuery>(), AbortToken).Returns(new BlobPage([_Info("globex/1.png")], null));

        var action = () => _AsTenantAsync(s => s.ListAsync(new BlobQuery("avatars"), AbortToken).AsTask());

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*outside the ambient tenant*");
    }

    [Fact]
    public async Task should_delete_only_the_tenant_prefix_when_deleting_all()
    {
        _inner.DeleteAllAsync(new BlobQuery("avatars", "acme/"), AbortToken).Returns(3);

        var deleted = await _AsTenantAsync(s => s.DeleteAllAsync(new BlobQuery("avatars"), AbortToken).AsTask());

        deleted.Should().Be(3);
    }

    [Fact]
    public async Task should_scope_the_location_when_deleting()
    {
        _inner.DeleteAsync(_ScopedAvatar, AbortToken).Returns(true);

        var deleted = await _AsTenantAsync(s => s.DeleteAsync(_Avatar, AbortToken).AsTask());

        deleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_scope_source_and_destination_when_moving_and_copying()
    {
        var destination = new BlobLocation("archive", "old/1.png");
        var scopedDestination = new BlobLocation("archive", "acme/old/1.png");
        _inner.MoveAsync(_ScopedAvatar, scopedDestination, AbortToken).Returns(true);
        _inner.CopyAsync(_ScopedAvatar, scopedDestination, AbortToken).Returns(true);

        var (moved, copied) = await _AsTenantAsync(async s =>
            (await s.MoveAsync(_Avatar, destination, AbortToken), await s.CopyAsync(_Avatar, destination, AbortToken))
        );

        moved.Should().BeTrue();
        copied.Should().BeTrue();
    }

    [Fact]
    public async Task should_scope_paths_and_restore_identity_when_bulk_uploading()
    {
        await using var content = new MemoryStream();
        IReadOnlyCollection<BlobUploadRequest>? forwarded = null;
        _inner
            .BulkUploadAsync("avatars", Arg.Do<IReadOnlyCollection<BlobUploadRequest>>(r => forwarded = r), AbortToken)
            .Returns([BlobBulkResult.Succeeded(new BlobLocation("avatars", "acme/1.png"))]);

        var results = await _AsTenantAsync(s =>
            s.BulkUploadAsync(
                    "avatars",
                    [new BlobUploadRequest("1.png", content), new BlobUploadRequest("../escape.png", content)],
                    AbortToken
                )
                .AsTask()
        );

        forwarded!.Select(r => r.Path).Should().Equal("acme/1.png");
        results.Should().HaveCount(2);
        var uploaded = results.Single(r => r.Outcome is BlobBulkOutcome.Succeeded);
        uploaded.Location.Should().Be(new BlobLocation("avatars", "1.png"));
        uploaded.Path.Should().Be("1.png");
        var rejected = results.Single(r => r.IsFailed);
        rejected.Path.Should().Be("../escape.png");
        rejected.Location.Should().BeNull();
        rejected.Exception.Should().BeOfType<ArgumentException>();
    }

    [Fact]
    public async Task should_not_turn_an_empty_path_into_the_tenant_root_when_bulk_deleting()
    {
        IReadOnlyCollection<string>? forwarded = null;
        _inner
            .BulkDeleteAsync("avatars", Arg.Do<IReadOnlyCollection<string>>(p => forwarded = p), AbortToken)
            .Returns([BlobBulkResult.NotFound(new BlobLocation("avatars", "acme/1.png"))]);

        var results = await _AsTenantAsync(s => s.BulkDeleteAsync("avatars", ["1.png", " "], AbortToken).AsTask());

        forwarded.Should().Equal("acme/1.png");
        results.Should().ContainSingle(r => r.Path == "1.png" && r.Outcome == BlobBulkOutcome.NotFound);
        results.Should().ContainSingle(r => r.Path == " " && r.IsFailed);
    }

    [Fact]
    public async Task should_not_call_the_store_when_every_bulk_entry_is_invalid()
    {
        var results = await _AsTenantAsync(s => s.BulkDeleteAsync("avatars", ["../a"], AbortToken).AsTask());

        results.Should().ContainSingle(r => r.IsFailed);
        await _inner.DidNotReceiveWithAnyArgs().BulkDeleteAsync(default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_scope_the_location_when_presigning()
    {
        var presigned = (IPresignedUrlBlobStorage)_inner;
        var expiry = TimeSpan.FromMinutes(5);
        var constraints = new PresignedUploadConstraints { ContentType = "image/png" };
        var downloadOptions = new PresignedDownloadOptions { FileName = "صورة.png", ContentType = "image/png" };
        presigned
            .GetPresignedDownloadUrlAsync(_ScopedAvatar, expiry, downloadOptions, AbortToken)
            .Returns(new Uri("https://d"));
        presigned
            .GetPresignedUploadUrlAsync(_ScopedAvatar, expiry, constraints, AbortToken)
            .Returns(new Uri("https://u"));
        var signedDownload = new PresignedBlobUrl(new Uri("https://de"), DateTimeOffset.UnixEpoch.AddDays(1));
        var signedUpload = new PresignedBlobUrl(new Uri("https://ue"), DateTimeOffset.UnixEpoch.AddDays(2));
        presigned
            .GetPresignedDownloadUrlWithExpiryAsync(_ScopedAvatar, expiry, downloadOptions, AbortToken)
            .Returns(signedDownload);
        presigned
            .GetPresignedUploadUrlWithExpiryAsync(_ScopedAvatar, expiry, constraints, AbortToken)
            .Returns(signedUpload);
        presigned.SupportedUploadConstraints.Returns(PresignedUploadConstraintKinds.ContentType);

        var (download, upload, downloadWithExpiry, uploadWithExpiry, supported) = await _AsTenantAsync(async s =>
        {
            var scoped = (IPresignedUrlBlobStorage)s;

            return (
                await scoped.GetPresignedDownloadUrlAsync(_Avatar, expiry, downloadOptions, AbortToken),
                await scoped.GetPresignedUploadUrlAsync(_Avatar, expiry, constraints, AbortToken),
                await scoped.GetPresignedDownloadUrlWithExpiryAsync(_Avatar, expiry, downloadOptions, AbortToken),
                await scoped.GetPresignedUploadUrlWithExpiryAsync(_Avatar, expiry, constraints, AbortToken),
                scoped.SupportedUploadConstraints
            );
        });

        download.Should().Be(new Uri("https://d"));
        upload.Should().Be(new Uri("https://u"));
        downloadWithExpiry.Should().Be(signedDownload);
        uploadWithExpiry.Should().Be(signedUpload);
        supported.Should().Be(PresignedUploadConstraintKinds.ContentType);
    }

    [Fact]
    public void should_not_claim_presign_when_the_wrapped_store_cannot_presign()
    {
        var (storage, _) = _Build(Substitute.For<IBlobStorage>());

        storage.Should().NotBeAssignableTo<IPresignedUrlBlobStorage>();
    }

    #endregion

    #region Fail closed

    [Fact]
    public async Task should_refuse_operations_when_no_tenant_is_set()
    {
        var (storage, _) = _Build();

        var existsAct = () => storage.ExistsAsync(_Avatar, AbortToken).AsTask();
        var deleteAllAct = () => storage.DeleteAllAsync(new BlobQuery("avatars"), AbortToken).AsTask();

        await existsAct.Should().ThrowAsync<MissingTenantContextException>();
        await deleteAllAct.Should().ThrowAsync<MissingTenantContextException>();
        await _inner.DidNotReceiveWithAnyArgs().ExistsAsync(default, AbortToken);
        await _inner.DidNotReceiveWithAnyArgs().DeleteAllAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_expose_the_wrapped_store_as_unscoped()
    {
        var (storage, _) = _Build();
        _inner.ExistsAsync(_Avatar, AbortToken).Returns(true);

        var unscoped = storage.Should().BeAssignableTo<IScopedBlobStorage>().Subject.Unscoped;
        var exists = await unscoped.ExistsAsync(_Avatar, AbortToken);

        unscoped.Should().BeSameAs(_inner);
        exists.Should().BeTrue("the unscoped store needs no tenant and receives the location unchanged");
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a:b")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("acme.hlmeta")]
    [InlineData("é")]
    [InlineData("Acme")]
    [InlineData("0190C7A2-7A5E-7B3C-9F2E-1D4C5B6A7E8F")]
    [InlineData("acme\n")]
    public async Task should_refuse_a_tenant_id_that_is_not_one_safe_path_segment(string tenantId)
    {
        var action = () => _AsTenantAsync(s => s.ExistsAsync(_Avatar, AbortToken).AsTask(), tenantId);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*path segment*");
        await _inner.DidNotReceiveWithAnyArgs().ExistsAsync(default, AbortToken);
    }

    [Theory]
    [InlineData("0190c7a2-7a5e-7b3c-9f2e-1d4c5b6a7e8f")]
    [InlineData("42")]
    [InlineData("acme_corp.eu")]
    public async Task should_accept_common_tenant_id_shapes(string tenantId)
    {
        await _AsTenantAsync(s => s.ExistsAsync(_Avatar, AbortToken).AsTask(), tenantId);

        await _inner.Received(1).ExistsAsync(new BlobLocation("avatars", $"{tenantId}/1.png"), AbortToken);
    }

    #endregion

    #region Container per tenant

    [Fact]
    public async Task should_use_the_tenant_container_and_prefix_the_logical_container_when_container_per_tenant()
    {
        await using var content = new MemoryStream();

        await _AsTenantAsync(
            s => s.UploadAsync(_Avatar, content, cancellationToken: AbortToken).AsTask(),
            containerPerTenant: true
        );

        await _inner
            .Received(1)
            .UploadAsync(new BlobLocation("app-acme", "avatars/1.png"), content, null, null, AbortToken);
    }

    [Fact]
    public async Task should_scope_the_query_to_the_tenant_container_when_container_per_tenant()
    {
        _inner
            .ListAsync(new BlobQuery("app-acme", "avatars/2026/"), AbortToken)
            .Returns(new BlobPage([_Info("avatars/2026/a.png")], null));

        var page = await _AsTenantAsync(
            s => s.ListAsync(new BlobQuery("avatars", "2026/"), AbortToken).AsTask(),
            containerPerTenant: true
        );

        page.Items.Select(i => i.BlobKey).Should().Equal("2026/a.png");
    }

    [Fact]
    public async Task should_restore_the_logical_container_in_bulk_results_when_container_per_tenant()
    {
        _inner
            .BulkDeleteAsync("app-acme", Arg.Any<IReadOnlyCollection<string>>(), AbortToken)
            .Returns([BlobBulkResult.Succeeded(new BlobLocation("app-acme", "avatars/1.png"))]);

        var results = await _AsTenantAsync(
            s => s.BulkDeleteAsync("avatars", ["1.png"], AbortToken).AsTask(),
            containerPerTenant: true
        );

        results.Should().ContainSingle().Which.Location.Should().Be(_Avatar);
    }

    [Theory]
    [InlineData("Acme")]
    [InlineData("a--b")]
    [InlineData("-acme")]
    [InlineData("a_b")]
    [InlineData("acme\n")]
    [InlineData("0190c7a2-7a5e-7b3c-9f2e-1d4c5b6a7e8f-0190c7a2-7a5e-7b3c-9f2e")]
    public async Task should_refuse_a_tenant_id_that_cannot_name_a_container(string tenantId)
    {
        var action = () =>
            _AsTenantAsync(s => s.ExistsAsync(_Avatar, AbortToken).AsTask(), tenantId, containerPerTenant: true);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*name a container*");
    }

    [Fact]
    public async Task should_refuse_a_tenant_id_with_trailing_newline_on_empty_bulk_calls_when_container_per_tenant()
    {
        var bulkUpload = () =>
            _AsTenantAsync(
                s => s.BulkUploadAsync("avatars", [], AbortToken).AsTask(),
                "acme\n",
                containerPerTenant: true
            );
        var bulkDelete = () =>
            _AsTenantAsync(
                s => s.BulkDeleteAsync("avatars", [], AbortToken).AsTask(),
                "acme\n",
                containerPerTenant: true
            );

        await bulkUpload.Should().ThrowAsync<InvalidOperationException>().WithMessage("*name a container*");
        await bulkDelete.Should().ThrowAsync<InvalidOperationException>().WithMessage("*name a container*");
    }

    [Fact]
    public async Task should_refuse_a_container_with_a_separator_when_container_per_tenant()
    {
        var action = () =>
            _AsTenantAsync(
                s => s.ExistsAsync(new BlobLocation("a/b", "c.png"), AbortToken).AsTask(),
                containerPerTenant: true
            );

        await action.Should().ThrowAsync<ArgumentException>().WithParameterName("container");
    }

    #endregion

    #region Public URL capability preservation

    [Fact]
    public async Task should_preserve_all_four_capability_combinations_of_presigned_and_public_url()
    {
        var cases = new (IBlobStorage Inner, bool ExpectPresigned, bool ExpectPublic)[]
        {
            (Substitute.For<IBlobStorage>(), false, false),
            (Substitute.For<IBlobStorage, IPresignedUrlBlobStorage>(), true, false),
            (Substitute.For<IBlobStorage, IPublicUrlBlobStorage>(), false, true),
            (Substitute.For<IBlobStorage, IPresignedUrlBlobStorage, IPublicUrlBlobStorage>(), true, true),
        };

        foreach (var (inner, expectPresigned, expectPublic) in cases)
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Services.AddHeadlessBlobs(blobs => blobs.RegisterDefaultProvider(s => s.AddSingleton(inner)));
            builder.AddHeadlessTenancy(tenancy => tenancy.Blobs(b => b.ScopeByTenant()));

            await using var sp = builder.Services.BuildServiceProvider();
            var storage = sp.GetRequiredService<IBlobStorage>();

            (storage is IPresignedUrlBlobStorage).Should().Be(expectPresigned);
            (storage is IPublicUrlBlobStorage).Should().Be(expectPublic);
        }
    }

    [Fact]
    public void should_rewrite_location_with_tenant_prefix_when_resolving_public_url()
    {
        // given
        var inner = Substitute.For<IBlobStorage, IPresignedUrlBlobStorage, IPublicUrlBlobStorage>();
        var expected = new Uri("https://cdn.example.com/media/acme/hero%20image%231.png");
        ((IPublicUrlBlobStorage)inner)
            .GetPublicUrl(new BlobLocation("assets", "acme/hero image#1.png"))
            .Returns(expected);

        var (storage, tenant) = _Build(inner);

        // when
        Uri? actual;

        using (tenant.Change(_Tenant))
        {
            actual = ((IPublicUrlBlobStorage)storage).GetPublicUrl(new BlobLocation("assets", "hero image#1.png"));
        }

        // then
        actual.Should().Be(expected);
    }

    [Fact]
    public void should_return_null_from_public_url_for_unmapped_container_per_tenant_bucket()
    {
        // given
        var inner = Substitute.For<IBlobStorage, IPublicUrlBlobStorage>();
        ((IPublicUrlBlobStorage)inner).GetPublicUrl(new BlobLocation("app-acme", "avatars/1.png")).Returns((Uri?)null);

        var (storage, tenant) = _Build(inner, options =>
        {
            options.Strategy = TenantBlobScopingStrategy.ContainerPerTenant;
            options.ContainerPrefix = "app-";
        });

        // when
        Uri? actual;

        using (tenant.Change(_Tenant))
        {
            actual = ((IPublicUrlBlobStorage)storage).GetPublicUrl(_Avatar);
        }

        // then
        actual.Should().BeNull();
        ((IPublicUrlBlobStorage)inner).Received(1).GetPublicUrl(new BlobLocation("app-acme", "avatars/1.png"));
    }

    [Fact]
    public void should_refuse_public_url_when_no_tenant_is_set()
    {
        // given
        var inner = Substitute.For<IBlobStorage, IPublicUrlBlobStorage>();
        var (storage, _) = _Build(inner);

        // when
        var action = () => ((IPublicUrlBlobStorage)storage).GetPublicUrl(_Avatar);

        // then
        action.Should().Throw<MissingTenantContextException>();
        ((IPublicUrlBlobStorage)inner).DidNotReceiveWithAnyArgs().GetPublicUrl(default);
    }

    [Fact]
    public async Task should_preserve_public_url_on_scoped_named_store_and_leave_unscoped_named_store_raw()
    {
        // given
        var scopedInner = Substitute.For<IBlobStorage, IPresignedUrlBlobStorage, IPublicUrlBlobStorage>();
        var unscopedInner = Substitute.For<IBlobStorage, IPublicUrlBlobStorage>();
        var scopedUrl = new Uri("https://cdn.example.com/assets/acme/1.png");
        var unscopedUrl = new Uri("https://cdn.example.com/shared/logo.png");
        ((IPublicUrlBlobStorage)scopedInner).GetPublicUrl(new BlobLocation("assets", "acme/1.png")).Returns(scopedUrl);
        ((IPublicUrlBlobStorage)unscopedInner)
            .GetPublicUrl(new BlobLocation("shared", "logo.png"))
            .Returns(unscopedUrl);

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddHeadlessBlobs(blobs =>
        {
            blobs.AddNamed("tenant-media", instance =>
                instance.RegisterProvider(s => s.AddKeyedSingleton("tenant-media", scopedInner))
            );
            blobs.AddNamed("shared-static", instance =>
                instance.RegisterProvider(s => s.AddKeyedSingleton("shared-static", unscopedInner))
            );
        });
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Blobs(b => b.ScopeByTenant(options => options.UnscopedStores.Add("shared-static")))
        );

        await using var sp = builder.Services.BuildServiceProvider();
        var provider = sp.GetRequiredService<IBlobStorageProvider>();
        var tenant = sp.GetRequiredService<ICurrentTenant>();

        var scopedStore = provider.GetStorage("tenant-media");
        var unscopedStore = provider.GetStorage("shared-static");

        // then
        scopedStore.Should().BeAssignableTo<IPresignedUrlBlobStorage>();
        scopedStore.Should().BeAssignableTo<IPublicUrlBlobStorage>();
        unscopedStore.Should().BeSameAs(unscopedInner);

        Uri? actualScoped;

        using (tenant.Change(_Tenant))
        {
            actualScoped = ((IPublicUrlBlobStorage)scopedStore).GetPublicUrl(new BlobLocation("assets", "1.png"));
        }

        actualScoped.Should().Be(scopedUrl);
        ((IPublicUrlBlobStorage)unscopedStore)
            .GetPublicUrl(new BlobLocation("shared", "logo.png"))
            .Should()
            .Be(unscopedUrl);
    }

    #endregion

    private async Task<T> _AsTenantAsync<T>(
        Func<IBlobStorage, Task<T>> action,
        string tenantId = _Tenant,
        bool containerPerTenant = false
    )
    {
        var (storage, tenant) = containerPerTenant ? _BuildContainerPerTenant() : _Build();
        using (tenant.Change(tenantId))
        {
            return await action(storage);
        }
    }

    private async Task _AsTenantAsync(
        Func<IBlobStorage, Task> action,
        string tenantId = _Tenant,
        bool containerPerTenant = false
    )
    {
        var (storage, tenant) = containerPerTenant ? _BuildContainerPerTenant() : _Build();
        using (tenant.Change(tenantId))
        {
            await action(storage);
        }
    }

    private (IBlobStorage Storage, ICurrentTenant Tenant) _Build(
        IBlobStorage? inner = null,
        Action<TenantBlobScopingOptions>? configure = null
    )
    {
        var store = inner ?? _inner;
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddHeadlessBlobs(blobs => blobs.RegisterDefaultProvider(s => s.AddSingleton(store)));
        builder.AddHeadlessTenancy(tenancy => tenancy.Blobs(b => b.ScopeByTenant(configure ?? (static _ => { }))));

        _provider = builder.Services.BuildServiceProvider();

        return (_provider.GetRequiredService<IBlobStorage>(), _provider.GetRequiredService<ICurrentTenant>());
    }

    private (IBlobStorage Storage, ICurrentTenant Tenant) _BuildContainerPerTenant() =>
        _Build(configure: options =>
        {
            options.Strategy = TenantBlobScopingStrategy.ContainerPerTenant;
            options.ContainerPrefix = "app-";
        });

    private static BlobInfo _Info(string key) =>
        new()
        {
            BlobKey = key,
            Created = DateTimeOffset.UnixEpoch,
            Modified = DateTimeOffset.UnixEpoch,
            Size = 10,
        };
}
