// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Headless.Blobs;
using Headless.Blobs.Azure;
using Headless.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

[Collection<AzureBlobStorageFixture>]
public sealed class AzureStorageTests(AzureBlobStorageFixture fixture) : BlobStorageTestsBase
{
    private BlobServiceClient _CreateClient()
    {
        return new BlobServiceClient(
            fixture.Container.GetConnectionString(),
            new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04)
        );
    }

    protected override IBlobStorage GetStorage()
    {
        return new AzureBlobStorage(
            _CreateClient(),
            new MimeTypeProvider(),
            TimeProvider.System,
            new OptionsWrapper<AzureStorageOptions>(new AzureStorageOptions()),
            new AzureBlobNamingNormalizer(),
            LoggerFactory.CreateLogger<AzureBlobStorage>()
        );
    }

    // Azure supports container lifecycle: the capability is a separately-resolved AzureBlobContainerManager sharing
    // the storage's Azurite endpoint (a fresh client over the same connection string), never a cast from IBlobStorage.
    protected override IBlobContainerManager GetContainerManager()
    {
        return new AzureBlobContainerManager(_CreateClient(), new AzureBlobNamingNormalizer(), PublicAccessType.None);
    }

    // Azurite reports deleting an already-absent blob in a batch as success rather than 404, so Ok(false) is not
    // observable against the emulator; AzureBlobStorageDeleteMappingTests pins the 404-to-Ok(false) mapping.
    protected override bool SupportsBulkDeleteAbsentReporting => false;

    protected override bool SupportsRefusedBlobDelete => true;

    protected override async ValueTask<IAsyncDisposable> RefuseBlobDeleteAsync(
        BlobLocation location,
        CancellationToken cancellationToken
    )
    {
        var (container, key) = BlobLocationResolver.Resolve(location, new AzureBlobNamingNormalizer());
        var leaseClient = _CreateClient().GetBlobContainerClient(container).GetBlobClient(key).GetBlobLeaseClient();
        await leaseClient.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: cancellationToken);

        return new LeaseHandle(leaseClient);
    }

    private sealed class LeaseHandle(BlobLeaseClient leaseClient) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await leaseClient.ReleaseAsync();
            }
            catch (RequestFailedException e) when (e.Status is 404 or 409)
            {
                // Already deleted or released.
            }
        }
    }

    #region Azure-specific: presigned URLs

    [Fact]
    public async Task can_round_trip_via_presigned_download_url()
    {
        await using var storage = GetStorage();
        var presigned = (IPresignedUrlBlobStorage)storage;
        var manager = GetContainerManager();

        var container = $"presign{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "file.txt");
        var content = "presigned-content"u8.ToArray();

        await manager.EnsureContainerAsync(container, AbortToken);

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

        var container = $"presign{Guid.NewGuid():N}";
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
        var manager = GetContainerManager();

        var container = $"presign{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "file.txt");
        var content = "presigned-upload"u8.ToArray();

        // The presigned PUT goes straight to Azure and does not create the container; ensure it first.
        await manager.EnsureContainerAsync(container, AbortToken);

        var uploadUrl = await presigned.GetPresignedUploadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            cancellationToken: AbortToken
        );

        using (var http = new HttpClient())
        using (var body = new ByteArrayContent(content))
        {
            // Azure block-blob PUT requires the blob-type header.
            body.Headers.Add("x-ms-blob-type", "BlockBlob");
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

    #region Azure-specific: delete-all paging

    [Fact]
    public async Task delete_all_async_removes_every_page_when_results_span_multiple_pages()
    {
        // Regression: an earlier do/while loop advanced before deleting, so the final page was never deleted. Exercise
        // the multi-page path with a tiny page size instead of 500+ blobs.
        await using var storage = GetStorage();
        var manager = GetContainerManager();

        var name = $"c{Guid.NewGuid():N}";
        await manager.EnsureContainerAsync(name, AbortToken);

        const int total = 5;

        for (var i = 0; i < total; i++)
        {
            await using var content = new MemoryStream("x"u8.ToArray());
            await storage.UploadAsync(
                new BlobLocation(name, "bulk", $"f{i}.txt"),
                content,
                cancellationToken: AbortToken
            );
        }

        // pageSize=2 over 5 blobs => 3 native pages; the bug left the last page undeleted and undercounted.
        var deleted = await storage.DeleteAllAsync(new BlobQuery(name, prefix: null, pageSize: 2), AbortToken);

        deleted.Should().Be(total);
        (await storage.GetBlobsListAsync(new BlobQuery(name), cancellationToken: AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task delete_all_clears_raw_backend_keys_that_blob_location_rejects()
    {
        // B1 regression: a blob written out-of-band whose name BlobLocation rejects (the reserved sidecar suffix)
        // must not make the container permanently un-clearable — DeleteAllAsync deletes the listed backend keys
        // directly instead of re-wrapping them in BlobLocation.
        await using var storage = GetStorage();
        var manager = GetContainerManager();

        var container = $"rawclear{Guid.NewGuid():N}";
        await manager.EnsureContainerAsync(container, AbortToken);

        // A framework-written blob plus a raw, backend-legal but BlobLocation-illegal key written natively.
        await storage.UploadContentAsync(new BlobLocation(container, "normal.txt"), "data", AbortToken);

        var containerClient = _CreateClient().GetBlobContainerClient(container);
        const string rawKey = "out-of-band" + BlobStorageHelpers.SidecarSuffix;
        await containerClient
            .GetBlobClient(rawKey)
            .UploadAsync(BinaryData.FromString("raw"), overwrite: false, AbortToken);

        var deleted = await storage.DeleteAllAsync(new BlobQuery(container), AbortToken);

        deleted.Should().Be(2);

        // Verify through the native client: nothing at all is left behind, including the BlobLocation-illegal key.
        var remaining = 0;

        await foreach (var _ in containerClient.GetBlobsAsync(cancellationToken: AbortToken))
        {
            remaining++;
        }

        remaining.Should().Be(0);
    }

    #endregion

    #region Container management capability

    [Fact]
    public async Task upload_to_missing_container_throws_until_container_manager_ensures_it()
    {
        await using var storage = GetStorage();
        var manager = GetContainerManager();
        var container = "missing" + Guid.NewGuid().ToString("N");
        var location = new BlobLocation(container, "nested/file.txt");

        var act = async () => await storage.UploadContentAsync(location, "payload", AbortToken);

        await act.Should().ThrowAsync<RequestFailedException>();
        (await manager.ContainerExistsAsync(container, AbortToken)).Should().BeFalse();

        await manager.EnsureContainerAsync(container, AbortToken);
        await storage.UploadContentAsync(location, "payload", AbortToken);
        (await storage.GetBlobContentAsync(location, AbortToken)).Should().Be("payload");
    }

    #endregion
}
