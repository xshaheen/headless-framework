// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Http.Headers;
using Headless.Blobs;
using Headless.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

/// <summary>
/// Runs the cross-provider conformance suite against RustFS through the public <c>UseS3Compatible</c> registration, so
/// the S3-compatible client and storage defaults are exercised end to end rather than hand-built.
/// </summary>
[Collection<RustFsFixture>]
public sealed class S3CompatibleRustFsBlobStorageTests(RustFsFixture fixture) : BlobStorageTestsBase
{
    private readonly List<ServiceProvider> _providers = [];

    private ServiceProvider _BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.TryAddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs =>
            blobs.UseS3Compatible(
                fixture.ConnectionString,
                RustFsFixture.AccessKey,
                RustFsFixture.SecretKey,
                options => options.AllowInsecureHttp = true
            )
        );

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return provider;
    }

    // Each call builds its own container so the conformance suite's per-call dispose never hits a shared singleton.
    protected override IBlobStorage GetStorage()
    {
        return _BuildProvider().GetRequiredService<IBlobStorage>();
    }

    protected override IBlobContainerManager GetContainerManager()
    {
        return _BuildProvider().GetRequiredService<IBlobContainerManager>();
    }

    // The AWS normalizer lowercases bucket names, so this maps onto ContainerName's backing bucket ("storage").
    protected override string NormalizationSensitiveContainer => "STORAGE";

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        _providers.Clear();

        await base.DisposeAsyncCore();
    }

    #region Provider-specific scenarios

    [Fact]
    public async Task should_upload_download_presign_and_delete_when_registered_through_use_s3_compatible()
    {
        // given
        await using var storage = GetStorage();
        var container = $"s3c-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "docs/report.txt");
        var content = "s3-compatible-content"u8.ToArray();
        await GetContainerManager().EnsureContainerAsync(container, AbortToken);

        // when
        await using (var stream = new MemoryStream(content))
        {
            await storage.UploadAsync(location, stream, cancellationToken: AbortToken);
        }

        byte[] readBytes;

        await using (var readBack = await storage.OpenReadStreamAsync(location, AbortToken))
        await using (var buffer = new MemoryStream())
        {
            await readBack!.Stream.CopyToAsync(buffer, AbortToken);
            readBytes = buffer.ToArray();
        }

        var url = await ((IPresignedUrlBlobStorage)storage).GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            cancellationToken: AbortToken
        );

        using var http = new HttpClient();
        var downloaded = await http.GetByteArrayAsync(url, AbortToken);

        var deleted = await storage.DeleteAsync(location, AbortToken);

        // then
        readBytes.Should().Equal(content);
        url.Scheme.Should().Be(Uri.UriSchemeHttp);
        downloaded.Should().Equal(content);
        deleted.Should().BeTrue();
        (await storage.ExistsAsync(location, AbortToken)).Should().BeFalse();
    }

    #endregion

    #region Token paging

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

    [Fact]
    public async Task presigned_upload_url_enforces_the_signed_content_type()
    {
        // RustFS validates presigned signatures; LocalStack skips that check by default, so it cannot prove this.
        await using var storage = GetStorage();
        var presigned = (IPresignedUrlBlobStorage)storage;

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "report.pdf");
        await GetContainerManager().EnsureContainerAsync(container, AbortToken);

        var uploadUrl = await presigned.GetPresignedUploadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            new PresignedUploadConstraints { ContentType = "application/pdf" },
            AbortToken
        );

        using var http = new HttpClient();

        using var wrongType = new ByteArrayContent("<html></html>"u8.ToArray());
        wrongType.Headers.ContentType = new MediaTypeHeaderValue("text/html");
        using var rejected = await http.PutAsync(uploadUrl, wrongType, AbortToken);

        using var rightType = new ByteArrayContent("%PDF-1.7"u8.ToArray());
        rightType.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        using var accepted = await http.PutAsync(uploadUrl, rightType, AbortToken);

        rejected.IsSuccessStatusCode.Should().BeFalse();
        accepted.IsSuccessStatusCode.Should().BeTrue();
    }
}
