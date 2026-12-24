// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Blobs;
using Headless.MultiTenancy;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SignedUrlEndpointTests : TestBase
{
    private static readonly BlobLocation _Report = new(SignedUrlTestApp.Container, "2026/q3.pdf");
    private static readonly TimeSpan _Expiry = TimeSpan.FromMinutes(15);

    [Fact]
    public async Task should_stream_blob_with_derived_content_type_and_safety_headers_when_download_url_is_valid()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        var url = await _DownloadUrlAsync(app.DefaultStorage);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(url, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.GetValues("Content-Security-Policy").Should().Equal("sandbox");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be("q3.pdf");
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("report-bytes");
    }

    [Fact]
    public async Task should_send_the_signed_file_name_and_content_type_when_download_url_carries_options()
    {
        const string fileName = "تقرير مارس.txt";
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        var url = await _DownloadUrlAsync(
            app.DefaultStorage,
            options: new PresignedDownloadOptions { FileName = fileName, ContentType = "text/plain" }
        );
        using var client = app.CreateClient();

        using var response = await client.GetAsync(url, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        response
            .Content.Headers.GetValues("Content-Disposition")
            .Should()
            .Equal(BlobStorageHelpers.BuildAttachmentContentDisposition(fileName));
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be(fileName);
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("report-bytes");
    }

    [Fact]
    public async Task should_ignore_header_overrides_added_to_the_query_when_download_url_is_valid()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        var url = await _DownloadUrlAsync(
            app.DefaultStorage,
            options: new PresignedDownloadOptions { FileName = "signed.pdf" }
        );
        using var client = app.CreateClient();

        using var response = await client.GetAsync(
            new Uri(url + "?response-content-disposition=inline&response-content-type=text%2Fhtml&rscd=inline"),
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be("signed.pdf");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_not_found_when_token_is_tampered(bool withOptions)
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        var options = withOptions
            ? new PresignedDownloadOptions { FileName = "signed.pdf", ContentType = "application/pdf" }
            : null;
        var url = await _DownloadUrlAsync(app.DefaultStorage, options: options);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(_TamperToken(url), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_start_and_serve_urls_when_key_ring_is_persisted_to_the_wrapped_store()
    {
        // Task.Run lets the timeout fail instead of hanging if signer/key-ring construction deadlocks.
        await using var app = await Task.Run(
                () => SignedUrlTestApp.StartAsync(AbortToken, persistKeysToBlobStorage: true),
                AbortToken
            )
            .WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        var url = await _DownloadUrlAsync(app.DefaultStorage);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(url, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("report-bytes");
    }

    [Fact]
    public async Task should_return_not_found_when_download_url_has_expired()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        var url = await _DownloadUrlAsync(app.DefaultStorage);
        using var client = app.CreateClient();

        app.Time.Advance(_Expiry);
        using var response = await client.GetAsync(url, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_serve_a_url_until_exactly_the_returned_expiry()
    {
        // given: the token keeps whole milliseconds, so the clock carries a finer part for it to drop.
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        app.Time.Advance(TimeSpan.FromMicroseconds(700));
        var presigned = await _Presigned(app.DefaultStorage)
            .GetPresignedDownloadUrlWithExpiryAsync(_Report, _Expiry, cancellationToken: AbortToken);
        using var client = app.CreateClient();

        // when
        app.Time.SetUtcNow(presigned.ExpiresAt.AddTicks(-1));
        using var before = await client.GetAsync(presigned.Url, AbortToken);
        app.Time.SetUtcNow(presigned.ExpiresAt);
        using var atExpiry = await client.GetAsync(presigned.Url, AbortToken);

        // then
        before.StatusCode.Should().Be(HttpStatusCode.OK);
        atExpiry.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_return_the_signed_expiry_when_minting_an_upload_url()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        var presigned = await _Presigned(app.DefaultStorage)
            .GetPresignedUploadUrlWithExpiryAsync(_Report, _Expiry, cancellationToken: AbortToken);
        using var client = app.CreateClient();
        using var body = new StringContent("report-bytes");

        app.Time.SetUtcNow(presigned.ExpiresAt.AddTicks(-1));
        using var response = await client.PutAsync(presigned.Url, body, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        presigned.ExpiresAt.Should().Be(new DateTimeOffset(2026, 9, 26, 10, 15, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task should_return_not_found_when_blob_does_not_exist()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        var url = await _DownloadUrlAsync(app.DefaultStorage);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(url, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_return_not_found_when_download_url_is_used_to_upload()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        var url = await _DownloadUrlAsync(app.DefaultStorage);
        using var client = app.CreateClient();
        using var body = new StringContent("overwrite");

        using var response = await client.PutAsync(url, body, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.DefaultStorage.ExistsAsync(_Report, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_return_not_found_when_upload_url_is_used_to_download()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "report-bytes");
        var url = await _UploadUrlAsync(app.DefaultStorage);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(url, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_serve_requested_range_when_download_sends_range_header()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "0123456789");
        var url = await _DownloadUrlAsync(app.DefaultStorage);
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(2, 5);

        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("2345");
    }

    [Fact]
    public async Task should_upload_to_named_store_through_its_keyed_presign_service()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        var presigned = app.App.Services.GetRequiredKeyedService<IPresignedUrlBlobStorage>(SignedUrlTestApp.NamedStore);
        var url = await presigned.GetPresignedUploadUrlAsync(_Report, _Expiry, cancellationToken: AbortToken);
        using var client = app.CreateClient();
        using var body = _Body("named-upload", "application/pdf");

        using var response = await client.PutAsync(url, body, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.NamedStorage.ExistsAsync(_Report, AbortToken)).Should().BeTrue();
        (await app.DefaultStorage.ExistsAsync(_Report, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_bind_url_to_its_store_when_same_location_exists_in_another_store()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        await _UploadAsync(app.DefaultStorage, _Report, "default-bytes");
        await _UploadAsync(app.NamedStorage, _Report, "named-bytes");
        var url = await _DownloadUrlAsync(app.NamedStorage);
        using var client = app.CreateClient();

        using var response = await client.GetAsync(url, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("named-bytes");
    }

    [Fact]
    public async Task should_store_body_when_upload_satisfies_constraints()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        var url = await _UploadUrlAsync(
            app.DefaultStorage,
            constraints: new PresignedUploadConstraints { ContentType = "application/pdf", MaxLength = 64 }
        );
        using var client = app.CreateClient();
        using var body = _Body("uploaded-bytes", "application/pdf");

        using var response = await client.PutAsync(url, body, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var stored = await app.DefaultStorage.OpenReadStreamAsync(_Report, AbortToken);
        using var reader = new StreamReader(stored!.Stream);
        (await reader.ReadToEndAsync(AbortToken)).Should().Be("uploaded-bytes");
    }

    [Theory]
    [InlineData("application/pdf", null, "<script>alert(1)</script>", "text/html", HttpStatusCode.UnsupportedMediaType)]
    [InlineData(null, 4L, "more-than-four-bytes", "application/pdf", HttpStatusCode.RequestEntityTooLarge)]
    public async Task should_reject_upload_when_constraints_are_violated(
        string? requiredContentType,
        long? maxLength,
        string payload,
        string bodyContentType,
        HttpStatusCode expectedStatus
    )
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        var url = await _UploadUrlAsync(
            app.DefaultStorage,
            constraints: new PresignedUploadConstraints { ContentType = requiredContentType, MaxLength = maxLength }
        );
        using var client = app.CreateClient();
        using var body = _Body(payload, bodyContentType);

        using var response = await client.PutAsync(url, body, AbortToken);

        response.StatusCode.Should().Be(expectedStatus);
        (await app.DefaultStorage.ExistsAsync(_Report, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_require_content_length_when_upload_has_max_length()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken);
        var url = await _UploadUrlAsync(
            app.DefaultStorage,
            constraints: new PresignedUploadConstraints { MaxLength = 64 }
        );
        using var client = app.CreateClient();
        using var body = new StreamContent(new UnknownLengthStream("abc"u8.ToArray()));

        using var response = await client.PutAsync(url, body, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.LengthRequired);
    }

    [Fact]
    public async Task should_serve_a_tenant_scoped_blob_to_an_anonymous_request_when_the_store_is_tenant_scoped()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken, scopeBlobsByTenant: true);
        var tenant = app.App.Services.GetRequiredService<ICurrentTenant>();
        Uri url;

        using (tenant.Change("acme"))
        {
            await _UploadAsync(app.DefaultStorage, _Report, "acme-report");
            url = await _DownloadUrlAsync(app.DefaultStorage);
        }

        using var client = app.CreateClient();
        using var response = await client.GetAsync(url, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("acme-report");
    }

    [Fact]
    public async Task should_write_typed_content_with_the_host_enum_naming_through_every_decorator()
    {
        await using var app = await SignedUrlTestApp.StartAsync(
            AbortToken,
            scopeBlobsByTenant: true,
            configureBuilder: builder =>
                builder.Services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName)
        );
        using var tenant = app.App.Services.GetRequiredService<ICurrentTenant>().Change("acme");

        await app.DefaultStorage.UploadContentAsync(_Report, UriKind.RelativeOrAbsolute, AbortToken);
        var text = await app.DefaultStorage.GetBlobContentAsync(_Report, AbortToken);
        var value = await app.DefaultStorage.GetBlobContentAsync<UriKind>(_Report, cancellationToken: AbortToken);

        text.Should().Be("\"relative_or_absolute\"");
        value.Should().Be(UriKind.RelativeOrAbsolute);
        StorageJson
            .For(app.NamedStorage)
            .Should()
            .BeSameAs(app.App.Services.GetRequiredService<EnumNaming>().StorageJsonOptions);
    }

    [Fact]
    public async Task should_refuse_unstable_logical_container_when_minting_tenant_url()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken, configureBuilder: builder =>
            builder.AddHeadlessTenancy(tenancy =>
                tenancy.Blobs(blobs =>
                    blobs.ScopeByTenant(options => options.Strategy = TenantBlobScopingStrategy.ContainerPerTenant)
                )
            )
        );
        using var tenant = app.App.Services.GetRequiredService<ICurrentTenant>().Change("acme");
        var location = new BlobLocation("daily:2026", "report.txt");

        var mint = () => _UploadUrlAsync(app.DefaultStorage, location).AsTask();

        await mint.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_land_a_signed_upload_under_the_minting_tenant_when_the_store_is_tenant_scoped()
    {
        await using var app = await SignedUrlTestApp.StartAsync(AbortToken, scopeBlobsByTenant: true);
        var tenant = app.App.Services.GetRequiredService<ICurrentTenant>();
        Uri url;

        using (tenant.Change("acme"))
        {
            url = await _UploadUrlAsync(app.DefaultStorage);
        }

        using var client = app.CreateClient();
        using var body = new StringContent("uploaded");
        using var response = await client.PutAsync(url, body, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using (tenant.Change("acme"))
        {
            (await app.DefaultStorage.GetBlobContentAsync(_Report, AbortToken)).Should().Be("uploaded");
        }

        using (tenant.Change("globex"))
        {
            (await app.DefaultStorage.ExistsAsync(_Report, AbortToken)).Should().BeFalse();
        }

        var physical = new BlobLocation(_Report.Container, "acme/" + _Report.Path);
        (await _Unscoped(app.DefaultStorage).ExistsAsync(physical, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_the_key_ring_at_host_level_when_it_is_persisted_to_a_tenant_scoped_store()
    {
        await using var app = await SignedUrlTestApp.StartAsync(
            AbortToken,
            persistKeysToBlobStorage: true,
            scopeBlobsByTenant: true
        );
        var tenant = app.App.Services.GetRequiredService<ICurrentTenant>();
        Uri url;

        using (tenant.Change("acme"))
        {
            await _UploadAsync(app.DefaultStorage, _Report, "acme-report");
            url = await _DownloadUrlAsync(app.DefaultStorage);
        }

        using var client = app.CreateClient();
        using var response = await client.GetAsync(url, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("acme-report");

        var keys = await _Unscoped(app.DefaultStorage)
            .GetBlobsListAsync(new BlobQuery("DataProtection"), cancellationToken: AbortToken);
        keys.Should().NotBeEmpty();
        keys.Should().OnlyContain(key => !key.BlobKey.Contains('/'), "the key ring is not inside a tenant prefix");
    }

    [Fact]
    public async Task should_keep_the_existing_blob_when_upload_fails()
    {
        var inner = Substitute.For<IBlobStorage>();
        inner
            .UploadAsync(default, default!, default, default, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromException(new IOException("connection reset")));

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddHeadlessBlobs(setup =>
        {
            setup.RegisterDefaultProvider(services => services.AddSingleton(inner));
            setup.UseSignedUrlEndpoint(options => options.BaseUrl = new Uri("http://localhost"));
        });
        await using var app = builder.Build();
        app.MapBlobSignedUrlEndpoint();
        await app.StartAsync(AbortToken);

        var url = await _UploadUrlAsync(app.Services.GetRequiredService<IBlobStorage>());
        using var client = app.GetTestClient();
        using var body = _Body("partial", "application/pdf");

        var act = async () => await client.PutAsync(url, body, AbortToken);

        await act.Should().ThrowAsync<IOException>();
        await inner.DidNotReceiveWithAnyArgs().DeleteAsync(default!, AbortToken);
    }

    private static ValueTask<Uri> _DownloadUrlAsync(
        IBlobStorage storage,
        BlobLocation? location = null,
        PresignedDownloadOptions? options = null
    ) => _Presigned(storage).GetPresignedDownloadUrlAsync(location ?? _Report, _Expiry, options, AbortToken);

    private static ValueTask<Uri> _UploadUrlAsync(
        IBlobStorage storage,
        BlobLocation? location = null,
        PresignedUploadConstraints? constraints = null
    ) => _Presigned(storage).GetPresignedUploadUrlAsync(location ?? _Report, _Expiry, constraints, AbortToken);

    private static Uri _TamperToken(Uri url)
    {
        // Flip a character carrying payload bits so the token stays valid base64url but fails authentication.
        var tampered = url.Segments[^1].ToCharArray();
        tampered[^2] = tampered[^2] == 'A' ? 'B' : 'A';

        return new Uri(url, new string(tampered));
    }

    private static IBlobStorage _Unscoped(IBlobStorage storage) =>
        storage.Should().BeAssignableTo<IScopedBlobStorage>().Subject.Unscoped;

    private static IPresignedUrlBlobStorage _Presigned(IBlobStorage storage) =>
        storage.Should().BeAssignableTo<IPresignedUrlBlobStorage>().Subject;

    private static async Task _UploadAsync(IBlobStorage storage, BlobLocation location, string content)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        await storage.UploadAsync(location, stream, cancellationToken: AbortToken);
    }

    private static ByteArrayContent _Body(string content, string contentType)
    {
        var body = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        body.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        return body;
    }

    /// <summary>A readable stream that cannot report its length, so the client sends the body without Content-Length.</summary>
    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();
    }
}
