// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.Endpoint;
using Tests.S3;
using tusdotnet.Stores;

namespace Tests;

/// <summary>
/// The TUS tenancy seam: what it records, what it makes an upload endpoint refuse, and where it makes the S3 store
/// keep a tenant's uploads.
/// </summary>
public sealed class TusTenancySetupTests : TestBase
{
    private const string _Prefix = "uploads/";

    private static TusEndpointTestHostSetup _Scoped(bool tenancyBeforeTus = false)
    {
        return new TusEndpointTestHostSetup
        {
            ConfigureTenancy = static tenancy => tenancy.Tus(static tus => tus.ScopeByTenant()),
            TenancyBeforeTus = tenancyBeforeTus,
        };
    }

    /// <summary>A scoped host whose endpoint stores uploads in the S3 store, over an in-memory bucket.</summary>
    private static TusEndpointTestHostSetup _ScopedOverS3(InMemoryS3 s3)
    {
        return new TusEndpointTestHostSetup
        {
            ConfigureTenancy = static tenancy => tenancy.Tus(static tus => tus.ScopeByTenant()),
            ConfigureServices = services => services.AddSingleton(s3.Client),
            ConfigureTus = static (tus, _) =>
                tus.UseS3(static options =>
                    {
                        options.Bucket = "bucket";
                        options.Prefix = _Prefix;
                    })
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize),
        };
    }

    [Fact]
    public void should_record_the_tus_seam_as_guarded()
    {
        // given
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());

        // when
        builder.AddHeadlessTenancy(tenancy => tenancy.Tus(tus => tus.ScopeByTenant()));

        // then
        var manifest = (TenantPostureManifest)
            builder.Services.Single(d => d.ServiceType == typeof(TenantPostureManifest)).ImplementationInstance!;
        var seam = manifest.GetSeam(HeadlessTusTenancyBuilder.Seam);
        seam.Should().NotBeNull();
        seam!.Seam.Should().Be("Tus");
        seam.Status.Should().Be(TenantPostureStatus.Guarded);
        seam.Capabilities.Should().Equal("scope-by-tenant");
    }

    [Fact]
    public async Task should_fail_startup_when_uploads_are_scoped_and_no_store_is_registered()
    {
        // given - the seam without AddHeadlessTus
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddHeadlessTenancy(tenancy => tenancy.Tus(tus => tus.ScopeByTenant()));
        using var host = builder.Build();

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        (await start.Should().ThrowAsync<HeadlessTenancyValidationException>())
            .Which.Diagnostics.Should()
            .ContainSingle()
            .Which.Should()
            .Match<HeadlessTenancyDiagnostic>(d =>
                d.Code == "HEADLESS_TENANCY_TUS_NO_STORE"
                && d.Seam == "Tus"
                && d.Severity == HeadlessTenancyDiagnosticSeverity.Error
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_require_a_tenant_whichever_registration_runs_first(bool tenancyBeforeTus)
    {
        // given - the host starts, so the seam found the store AddHeadlessTus registered
        await using var host = await TusEndpointTestHost.StartAsync(_Scoped(tenancyBeforeTus), AbortToken);

        // when - a creating request outside any tenant
        using var refused = await host.CreateAsync(uploadLength: 10);

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(AbortToken)).Should().Be("The request has no tenant.");
        Directory.EnumerateFileSystemEntries(host.Directory).Should().BeEmpty();

        // and the same request inside a tenant creates the upload
        host.Tenant = "acme";
        using var created = await host.CreateAsync(uploadLength: 10);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("Acme")]
    [InlineData("a/b")]
    [InlineData(".hidden")]
    public async Task should_refuse_a_create_whose_tenant_id_cannot_be_a_path_segment(string tenantId)
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(_Scoped(), AbortToken);
        host.Tenant = tenantId;

        // when
        using var response = await host.CreateAsync(uploadLength: 10);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be("The request's tenant id cannot be used to store uploads.");
        Directory.EnumerateFileSystemEntries(host.Directory).Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_any_tenant_id_while_uploads_are_not_scoped()
    {
        // given - tenancy without the seam: the tenant is only recorded on the upload, never used as a path
        await using var host = await TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup { RegisterCurrentTenant = true },
            AbortToken
        );
        host.Tenant = "Acme";

        // when
        using var response = await host.CreateAsync(uploadLength: 10);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("HEAD", null)]
    [InlineData("PATCH", null)]
    [InlineData("DELETE", null)]
    [InlineData("HEAD", "Acme")]
    [InlineData("HEAD", "globex")]
    public async Task should_answer_404_for_an_existing_upload_to_a_caller_outside_its_tenant(
        string method,
        string? callerTenant
    )
    {
        // given - an upload of tenant acme in a store that refuses to look anywhere outside a tenant
        var s3 = new InMemoryS3();
        await using var host = await TusEndpointTestHost.StartAsync(_ScopedOverS3(s3), AbortToken);
        host.Tenant = "acme";
        var location = await host.CreateUploadAsync(uploadLength: 10);
        var unknown = $"{TusEndpointTestHost.Route}/{Guid.NewGuid():n}";

        // when - the same user with no tenant, with a tenant no upload can be stored under, or in another tenant
        host.Tenant = callerTenant;
        using var response = await _SendAsync(host, method, location);
        using var reference = await _SendAsync(host, method, unknown);

        // then - the answer an id that was never created gets
        reference.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await TusEndpointTestHost.DescribeAsync(response, AbortToken))
            .Should()
            .Be(await TusEndpointTestHost.DescribeAsync(reference, AbortToken));

        // and the upload is still its tenant's
        host.Tenant = "acme";
        using var own = await host.HeadAsync(location);
        own.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_keep_an_upload_created_through_the_endpoint_under_its_tenants_folder()
    {
        // given
        var s3 = new InMemoryS3();
        await using var host = await TusEndpointTestHost.StartAsync(_ScopedOverS3(s3), AbortToken);
        host.Tenant = "acme";

        // when
        var fileId = TusEndpointTestHost.FileIdOf(await host.CreateUploadAsync(uploadLength: 10));

        // then
        s3.Exists($"{_Prefix}.tus/.tenants/acme/{fileId}/info").Should().BeTrue();
        s3.Exists($"{_Prefix}.tus/{fileId}/info").Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_make_the_s3_store_keep_each_tenants_uploads_apart(bool tenancyBeforeTus)
    {
        // given
        var s3 = new InMemoryS3();
        await using var provider = _BuildS3Host(s3, scoped: true, tenancyBeforeTus);
        var store = provider.GetRequiredService<TusS3Store>();
        var tenant = provider.GetRequiredService<ICurrentTenant>();
        string acmeId;

        // when
        using (tenant.Change("acme"))
        {
            acmeId = await store.CreateFileAsync(10, metadata: null, AbortToken);
        }

        // then - stored under acme, found by acme, and missing for every other tenant
        s3.Exists($"{_Prefix}.tus/.tenants/acme/{acmeId}/info").Should().BeTrue();

        using (tenant.Change("acme"))
        {
            (await store.FileExistAsync(acmeId, AbortToken)).Should().BeTrue();
        }

        using (tenant.Change("globex"))
        {
            (await store.FileExistAsync(acmeId, AbortToken)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_refuse_a_scoped_store_call_with_no_ambient_tenant()
    {
        // given
        var s3 = new InMemoryS3();
        await using var provider = _BuildS3Host(s3, scoped: true);
        var store = provider.GetRequiredService<TusS3Store>();

        // when
        var create = () => store.CreateFileAsync(10, metadata: null, AbortToken);
        var read = () => store.FileExistAsync(Guid.NewGuid().ToString("n"), AbortToken);

        // then - nothing is written or read outside a tenant
        await create.Should().ThrowAsync<MissingTenantContextException>();
        await read.Should().ThrowAsync<MissingTenantContextException>();
        s3.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Acme")]
    [InlineData("a/b")]
    [InlineData(".hidden")]
    public async Task should_refuse_a_scoped_store_call_whose_tenant_id_cannot_be_a_path_segment(string tenantId)
    {
        // given
        var s3 = new InMemoryS3();
        await using var provider = _BuildS3Host(s3, scoped: true);
        var store = provider.GetRequiredService<TusS3Store>();

        // when
        var create = async () =>
        {
            using (provider.GetRequiredService<ICurrentTenant>().Change(tenantId))
            {
                await store.CreateFileAsync(10, metadata: null, AbortToken);
            }
        };

        // then
        await create.Should().ThrowAsync<InvalidOperationException>().WithMessage("*path segment*");
        s3.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_the_s3_keys_as_they_were_while_uploads_are_not_scoped()
    {
        // given - a host with tenancy but without the seam
        var s3 = new InMemoryS3();
        await using var provider = _BuildS3Host(s3, scoped: false);
        var store = provider.GetRequiredService<TusS3Store>();
        string inTenant;

        // when - one upload inside a tenant and one outside
        using (provider.GetRequiredService<ICurrentTenant>().Change("acme"))
        {
            inTenant = await store.CreateFileAsync(10, metadata: null, AbortToken);
        }

        var outside = await store.CreateFileAsync(10, metadata: null, AbortToken);

        // then
        s3.Exists($"{_Prefix}.tus/{inTenant}/info").Should().BeTrue();
        s3.Exists($"{_Prefix}.tus/{outside}/info").Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_a_store_passed_to_use_store_with_its_own_layout()
    {
        // given - a store the application constructed itself
        await using var host = await TusEndpointTestHost.StartAsync(_Scoped(), AbortToken);
        host.Tenant = "acme";

        // when
        var fileId = TusEndpointTestHost.FileIdOf(await host.CreateUploadAsync(uploadLength: 10));

        // then - the disk store keeps the file where it always does
        host.Store.Should().BeOfType<TusDiskStore>();
        File.Exists(Path.Combine(host.Directory, fileId)).Should().BeTrue();
    }

    [Fact]
    public async Task should_serve_tenantless_and_tenant_scoped_endpoints_together_on_s3()
    {
        // given - one S3 store with ScopeByTenant(): "documents" requires a tenant, "avatars" allows tenantless
        var s3 = new InMemoryS3();
        var setup = _MixedOverS3(s3);
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var content = "avatar-bytes"u8.ToArray();

        // when - tenantless caller creates on both endpoints
        using var refusedDocument = await host.SendAsync(
            HttpMethod.Post,
            "/documents",
            static request => request.Headers.Add("Upload-Length", "10")
        );
        using var createdAvatar = await host.SendAsync(
            HttpMethod.Post,
            "/avatars",
            request => request.Headers.Add("Upload-Length", content.Length.ToString(CultureInfo.InvariantCulture))
        );
        var avatarLocation = createdAvatar.Headers.Location!.ToString();
        var avatarId = TusEndpointTestHost.FileIdOf(avatarLocation);
        using var patchedAvatar = await host.PatchAsync(avatarLocation, content, offset: 0);

        // then - documents refuses with 403; avatars stores unscoped in S3 and completes
        refusedDocument.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        createdAvatar.StatusCode.Should().Be(HttpStatusCode.Created);
        patchedAvatar.StatusCode.Should().Be(HttpStatusCode.NoContent);
        s3.Exists($"{_Prefix}{avatarId}").Should().BeTrue();
        s3.Exists($"{_Prefix}.tus-completed/{avatarId}").Should().BeTrue();

        // and the tenantless caller can claim, read, and delete the finished upload through ITusUploads
        using var claimed = await host.SendAsync(HttpMethod.Get, $"/claims/avatars/{avatarId}");
        claimed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await claimed.Content.ReadAsByteArrayAsync(AbortToken)).Should().Equal(content);

        // while a caller in tenant "acme" cannot see the tenantless upload
        host.Tenant = "acme";
        using var crossTenantHead = await host.HeadAsync(avatarLocation);
        using var crossTenantClaim = await host.SendAsync(HttpMethod.Get, $"/claims/avatars/{avatarId}");
        crossTenantHead.StatusCode.Should().Be(HttpStatusCode.NotFound);
        crossTenantClaim.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // and a caller in tenant "acme" uploading on "avatars" still lands under .tenants/acme/
        using var tenantAvatar = await host.SendAsync(
            HttpMethod.Post,
            "/avatars",
            request => request.Headers.Add("Upload-Length", content.Length.ToString(CultureInfo.InvariantCulture))
        );
        var tenantAvatarLocation = tenantAvatar.Headers.Location!.ToString();
        var tenantAvatarId = TusEndpointTestHost.FileIdOf(tenantAvatarLocation);
        tenantAvatar.StatusCode.Should().Be(HttpStatusCode.Created);
        s3.Exists($"{_Prefix}.tus/.tenants/acme/{tenantAvatarId}/info").Should().BeTrue();

        // and a tenantless caller cannot see acme's upload on the same "avatars" endpoint
        host.Tenant = null;
        using var unscopedHeadOfTenantUpload = await host.HeadAsync(tenantAvatarLocation);
        unscopedHeadOfTenantUpload.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // deleting the tenantless upload removes it from S3
        using var deleted = await host.SendAsync(HttpMethod.Delete, $"/claims/avatars/{avatarId}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        s3.Exists($"{_Prefix}{avatarId}").Should().BeFalse();
    }

    [Theory]
    [InlineData("Acme")]
    [InlineData("a/b")]
    [InlineData(".hidden")]
    public async Task should_still_refuse_invalid_tenant_segments_on_an_allow_tenantless_endpoint(string tenantId)
    {
        // given
        var s3 = new InMemoryS3();
        await using var host = await TusEndpointTestHost.StartAsync(_MixedOverS3(s3), AbortToken);
        host.Tenant = tenantId;

        // The host's startup check lists the bucket once; only the two requests below are under test.
        await host.Services.WaitForWarmupAsync(AbortToken);
        s3.ClearRequests();

        // when
        using var created = await host.SendAsync(
            HttpMethod.Post,
            "/avatars",
            static request => request.Headers.Add("Upload-Length", "10")
        );
        using var head = await host.HeadAsync($"/avatars/{Guid.NewGuid():n}");

        // then
        created.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        head.StatusCode.Should().Be(HttpStatusCode.NotFound);
        s3.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task should_find_unchecked_by_endpoint_for_tenantless_and_tenant_uploads()
    {
        // given - finished tenantless and tenant-scoped uploads on "avatars", plus a tenant-scoped upload on "documents"
        var s3 = new InMemoryS3();
        await using var host = await TusEndpointTestHost.StartAsync(_MixedOverS3(s3), AbortToken);
        var uploads = host.Services.GetRequiredService<ITusUploads>();
        var currentTenant = host.Services.GetRequiredService<ICurrentTenant>();
        var unscopedBytes = "host-avatar"u8.ToArray();
        var tenantBytes = "tenant-avatar"u8.ToArray();

        // upload tenantless on "avatars"
        var unscopedLocation = await _UploadAtAsync(host, "/avatars", unscopedBytes);
        var unscopedId = TusEndpointTestHost.FileIdOf(unscopedLocation);

        // upload in tenant "acme" on "avatars" and "documents"
        host.Tenant = "acme";
        var acmeAvatarLocation = await _UploadAtAsync(host, "/avatars", tenantBytes);
        var acmeAvatarId = TusEndpointTestHost.FileIdOf(acmeAvatarLocation);
        var acmeDocLocation = await _UploadAtAsync(host, "/documents", "doc"u8.ToArray());
        var acmeDocId = TusEndpointTestHost.FileIdOf(acmeDocLocation);

        // when / then - outside any tenant: "avatars" finds only the tenantless upload; "documents" throws
        var foundUnscoped = await uploads.FindUncheckedAsync(unscopedId, "avatars", AbortToken);
        foundUnscoped.Should().NotBeNull();
        foundUnscoped!.TenantId.Should().BeNull();
        foundUnscoped.EndpointName.Should().Be("avatars");
        await using (var stream = await foundUnscoped.OpenContentAsync(AbortToken))
        {
            await using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, AbortToken);
            buffer.ToArray().Should().Equal(unscopedBytes);
        }

        (await uploads.FindUncheckedAsync(acmeAvatarId, "avatars", AbortToken)).Should().BeNull();

        var missingTenantOnDoc = () => uploads.FindUncheckedAsync(acmeDocId, "documents", AbortToken);
        await missingTenantOnDoc.Should().ThrowAsync<MissingTenantContextException>();

        // inside tenant "acme": finds acme's uploads only on their own endpoints
        TusUpload? foundAcmeAvatar;

        using (currentTenant.Change("acme"))
        {
            foundAcmeAvatar = await uploads.FindUncheckedAsync(acmeAvatarId, "avatars", AbortToken);
            foundAcmeAvatar.Should().NotBeNull();
            foundAcmeAvatar!.TenantId.Should().Be("acme");

            (await uploads.FindUncheckedAsync(acmeDocId, "avatars", AbortToken)).Should().BeNull();
            (await uploads.FindUncheckedAsync(unscopedId, "avatars", AbortToken)).Should().BeNull();
        }

        // a tenant's upload stays bound to its tenant: once the ambient tenant is gone, it is still read from its
        // tenant's folder, never from the uploads kept outside any tenant
        await using (var stream = await foundAcmeAvatar!.OpenContentAsync(AbortToken))
        {
            await using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, AbortToken);
            buffer.ToArray().Should().Equal(tenantBytes);
        }

        // and inside another tenant it is still deleted from its own
        using (currentTenant.Change("globex"))
        {
            await foundAcmeAvatar.DeleteAsync(AbortToken);
        }

        s3.Exists($"{_Prefix}.tus/.tenants/acme/{acmeAvatarId}/info").Should().BeFalse();
        s3.Exists($"{_Prefix}{unscopedId}").Should().BeTrue();

        using (currentTenant.Change("acme"))
        {
            (await uploads.FindUncheckedAsync(acmeAvatarId, "avatars", AbortToken)).Should().BeNull();
        }

        // undeclared endpoint throws
        var unknownEndpoint = () => uploads.FindUncheckedAsync(unscopedId, "unknown", AbortToken);
        await unknownEndpoint.Should().ThrowAsync<InvalidOperationException>();

        // deleting the tenantless upload via TusUpload.DeleteAsync works outside any tenant
        await foundUnscoped.DeleteAsync(AbortToken);
        s3.Exists($"{_Prefix}{unscopedId}").Should().BeFalse();
    }

    [Fact]
    public async Task should_find_unchecked_a_tenantless_upload_of_the_default_endpoint()
    {
        // given - the default endpoint allows tenantless uploads in a tenant-scoped host
        var s3 = new InMemoryS3();
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTenancy = static tenancy => tenancy.Tus(static tus => tus.ScopeByTenant()),
            ConfigureServices = services => services.AddSingleton(s3.Client),
            ConfigureTus = static (tus, _) =>
            {
                tus.UseS3(static options =>
                {
                    options.Bucket = "bucket";
                    options.Prefix = _Prefix;
                });
                tus.ConfigureExpiredUploadsCleanup(static options => options.Enabled = false);
                tus.AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AllowTenantless();
            },
            Map = static endpoints => endpoints.MapHeadlessTus("/files"),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var uploads = host.Services.GetRequiredService<ITusUploads>();
        var fileId = TusEndpointTestHost.FileIdOf(await _UploadAtAsync(host, "/files", "avatar"u8.ToArray()));

        // when - outside a request and outside any tenant
        var found = await uploads.FindUncheckedAsync(fileId, endpointName: "", AbortToken);

        // then
        found.Should().NotBeNull();
        found!.TenantId.Should().BeNull();
        found.EndpointName.Should().BeEmpty();
    }

    [Fact]
    public async Task should_filter_by_endpoint_in_find_unchecked_when_tenancy_is_not_scoped()
    {
        // given
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureTus = static (tus, store) =>
            {
                tus.UseStore(store);
                tus.AddUploadEndpoint("avatars", static options => options.MaxSize = 1000);
                tus.AddUploadEndpoint("documents", static options => options.MaxSize = 1000);
            },
            Map = static endpoints =>
            {
                endpoints.MapHeadlessTus("/avatars", "avatars");
                endpoints.MapHeadlessTus("/documents", "documents");
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var uploads = host.Services.GetRequiredService<ITusUploads>();
        var avatarLocation = await _UploadAtAsync(host, "/avatars", "img"u8.ToArray());
        var avatarId = TusEndpointTestHost.FileIdOf(avatarLocation);

        // when / then
        (await uploads.FindUncheckedAsync(avatarId, "avatars", AbortToken))
            .Should()
            .NotBeNull();
        (await uploads.FindUncheckedAsync(avatarId, "documents", AbortToken)).Should().BeNull();
    }

    private static TusEndpointTestHostSetup _MixedOverS3(InMemoryS3 s3)
    {
        return new TusEndpointTestHostSetup
        {
            ConfigureTenancy = static tenancy => tenancy.Tus(static tus => tus.ScopeByTenant()),
            ConfigureServices = services => services.AddSingleton(s3.Client),
            ConfigureTus = static (tus, _) =>
            {
                tus.UseS3(static options =>
                {
                    options.Bucket = "bucket";
                    options.Prefix = _Prefix;
                });
                tus.ConfigureExpiredUploadsCleanup(static options => options.Enabled = false);
                tus.AddUploadEndpoint(
                    "documents",
                    static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize
                );
                tus.AddUploadEndpoint("avatars", static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AllowTenantless();
            },
            Map = static endpoints =>
            {
                endpoints.MapHeadlessTus("/documents", "documents");
                endpoints.MapHeadlessTus("/avatars", "avatars");
                endpoints.MapGet(
                    "/claims/{endpointName}/{fileId}",
                    static async (
                        string endpointName,
                        string fileId,
                        ITusUploads uploads,
                        CancellationToken cancellationToken
                    ) =>
                    {
                        var upload = await uploads.FindAsync(fileId, endpointName, cancellationToken);

                        if (upload is null)
                        {
                            return Results.NotFound();
                        }

                        await using var content = await upload.OpenContentAsync(cancellationToken);
                        await using var buffer = new MemoryStream();
                        await content.CopyToAsync(buffer, cancellationToken);

                        return Results.Bytes(buffer.ToArray());
                    }
                );
                endpoints.MapDelete(
                    "/claims/{endpointName}/{fileId}",
                    static async (
                        string endpointName,
                        string fileId,
                        ITusUploads uploads,
                        CancellationToken cancellationToken
                    ) =>
                    {
                        var upload = await uploads.FindAsync(fileId, endpointName, cancellationToken);

                        if (upload is null)
                        {
                            return Results.NotFound();
                        }

                        await upload.DeleteAsync(cancellationToken);

                        return Results.NoContent();
                    }
                );
            },
        };
    }

    private static async Task<string> _UploadAtAsync(TusEndpointTestHost host, string route, byte[] content)
    {
        using var created = await host.SendAsync(
            HttpMethod.Post,
            route,
            request => request.Headers.Add("Upload-Length", content.Length.ToString(CultureInfo.InvariantCulture))
        );
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var location = created.Headers.Location!.ToString();
        using var patched = await host.PatchAsync(location, content, offset: 0);
        patched.StatusCode.Should().Be(HttpStatusCode.NoContent);

        return location;
    }

    private static ServiceProvider _BuildS3Host(InMemoryS3 s3, bool scoped, bool tenancyBeforeTus = false)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<IAmazonS3>(s3.Client);

        void addTus() =>
            builder.Services.AddHeadlessTus(tus =>
                tus.UseS3(options =>
                {
                    options.Bucket = "bucket";
                    options.Prefix = _Prefix;
                })
            );

        void addTenancy() =>
            builder.AddHeadlessTenancy(tenancy =>
            {
                if (scoped)
                {
                    tenancy.Tus(tus => tus.ScopeByTenant());
                }
            });

        if (tenancyBeforeTus)
        {
            addTenancy();
            addTus();
        }
        else
        {
            addTus();
            addTenancy();
        }

        if (!scoped)
        {
            builder.Services.AddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
            builder.Services.AddSingleton<ICurrentTenant, CurrentTenant>();
        }

        return builder.Services.BuildServiceProvider();
    }

    private static Task<HttpResponseMessage> _SendAsync(TusEndpointTestHost host, string method, string location)
    {
        return method switch
        {
            "HEAD" => host.HeadAsync(location),
            "PATCH" => host.PatchAsync(location, new byte[10], offset: 0),
            "DELETE" => host.DeleteAsync(location),
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Not a method this scenario sends."),
        };
    }
}
