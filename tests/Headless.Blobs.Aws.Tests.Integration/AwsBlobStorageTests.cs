// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Headless.Blobs;
using Headless.Blobs.Aws;
using Headless.IO;
using Microsoft.Extensions.Options;

namespace Tests;

[Collection<AwsBlobStorageFixture>]
public sealed class AwsBlobStorageTests(AwsBlobStorageFixture fixture) : BlobStorageTestsBase
{
    // AWS S3 supports container (bucket) lifecycle, so the conformance suite resolves the dedicated
    // IBlobContainerManager capability (constructed directly, never cast from the storage instance).
    private AwsBlobContainerManager? _manager;

    private AmazonS3Client _CreateClient()
    {
        var s3Config = new AmazonS3Config
        {
            RegionEndpoint = RegionEndpoint.USEast1,
            ServiceURL = fixture.Container.GetConnectionString(),
            ForcePathStyle = true,
        };

        var awsCredentials = new BasicAWSCredentials("xxx", "xxx");

        return new AmazonS3Client(awsCredentials, s3Config);
    }

    protected override IBlobStorage GetStorage()
    {
#pragma warning disable CA2000 // Disposed by AwsBlobStorage on its own DisposeAsync.
        var amazonS3Client = _CreateClient();
#pragma warning restore CA2000

        var options = new OptionsWrapper<AwsBlobStorageOptions>(new AwsBlobStorageOptions());

        return new AwsBlobStorage(
            amazonS3Client,
            new MimeTypeProvider(),
            TimeProvider.System,
            options,
            new AwsBlobNamingNormalizer()
        );
    }

    // Container management is a separately-resolved capability (never a cast from IBlobStorage). The fixture owns the
    // LocalStack endpoint, so the manager is constructed from a per-test S3 client + the AWS normalizer and cached.
    protected override IBlobContainerManager GetContainerManager()
    {
#pragma warning disable CA2000 // Owned + disposed by the AwsBlobContainerManager, released in DisposeAsyncCore.
        return _manager ??= new AwsBlobContainerManager(_CreateClient(), new AwsBlobNamingNormalizer());
#pragma warning restore CA2000
    }

    // Mixed-case container that the AWS normalizer lowercases onto ContainerName's backing bucket ("storage"), so the
    // normalization round-trip proves upload, bulk-delete, and info all route through the same resolve seam (H1/H2).
    protected override string NormalizationSensitiveContainer => "STORAGE";

    protected override async ValueTask DisposeAsyncCore()
    {
        _manager?.Dispose();
        _manager = null;

        await base.DisposeAsyncCore();
    }

    #region Provider-specific scenarios

    [Fact]
    public async Task upload_throws_when_bucket_missing()
    {
        // The data plane never auto-creates a missing bucket; a missing
        // top-level container surfaces as an S3 error rather than silently creating the bucket.
        await using var storage = GetStorage();

        var location = new BlobLocation($"missing-{Guid.NewGuid():N}", "file.txt");
        await using var stream = new MemoryStream("hello"u8.ToArray());

        var act = async () => await storage.UploadAsync(location, stream, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<AmazonS3Exception>();
    }

    [Fact]
    public async Task can_round_trip_via_presigned_download_url()
    {
        await using var storage = GetStorage();
        var presigned = (IPresignedUrlBlobStorage)storage;

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "file.txt");
        var content = "presigned-content"u8.ToArray();

        // The bucket must exist before the upload; ensure it through the container-management capability.
        await GetContainerManager().EnsureContainerAsync(container, AbortToken);

        await using (var stream = new MemoryStream(content))
        {
            await storage.UploadAsync(location, stream, cancellationToken: AbortToken);
        }

        var url = await presigned.GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            cancellationToken: AbortToken
        );

        using var http = new HttpClient();
        var downloaded = await http.GetByteArrayAsync(url, AbortToken);

        downloaded.Should().Equal(content);
    }

    [Fact]
    public async Task presigned_download_url_sends_the_signed_file_name_and_content_type()
    {
        await using var storage = GetStorage();
        var presigned = (IPresignedUrlBlobStorage)storage;
        const string fileName = "تقرير مارس.pdf";

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "report.bin");
        var content = "presigned-content"u8.ToArray();

        await GetContainerManager().EnsureContainerAsync(container, AbortToken);

        await using (var stream = new MemoryStream(content))
        {
            await storage.UploadAsync(location, stream, "application/octet-stream", cancellationToken: AbortToken);
        }

        var url = await presigned.GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            new PresignedDownloadOptions { FileName = fileName, ContentType = "application/pdf" },
            AbortToken
        );

        using var http = new HttpClient();
        using var response = await http.GetAsync(url, AbortToken);

        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be(fileName);
        (await response.Content.ReadAsByteArrayAsync(AbortToken)).Should().Equal(content);
    }

    [Fact]
    public async Task can_round_trip_via_presigned_upload_url()
    {
        await using var storage = GetStorage();
        var presigned = (IPresignedUrlBlobStorage)storage;

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "file.txt");
        var content = "presigned-upload"u8.ToArray();

        // The presigned PUT goes straight to S3 and does not create the bucket; ensure it first.
        await GetContainerManager().EnsureContainerAsync(container, AbortToken);

        var uploadUrl = await presigned.GetPresignedUploadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            cancellationToken: AbortToken
        );

        using (var http = new HttpClient())
        using (var body = new ByteArrayContent(content))
        {
            var response = await http.PutAsync(uploadUrl, body, AbortToken);
            response.EnsureSuccessStatusCode();
        }

        await using var readBack = await storage.OpenReadStreamAsync(location, AbortToken);
        readBack.Should().NotBeNull();

        await using var buffer = new MemoryStream();
        await readBack!.Stream.CopyToAsync(buffer, AbortToken);
        buffer.ToArray().Should().Equal(content);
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
}
