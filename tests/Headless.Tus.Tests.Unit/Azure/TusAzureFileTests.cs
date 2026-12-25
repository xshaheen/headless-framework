// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Headless.Testing.Tests;
using Headless.Tus.Models;
using Microsoft.Extensions.Logging;
using NSubstitute.ExceptionExtensions;
using tusdotnet.Interfaces;

namespace Tests.Azure;

public sealed class TusAzureFileTests : TestBase
{
    #region TusAzureFile - FromBlobProperties Factory

    [Fact]
    public void should_create_from_blob_properties()
    {
        // given
        var fileId = Faker.Random.Guid().ToString();
        var blobName = Faker.System.FileName();
        var contentLength = Faker.Random.Long(1, 10_000_000);
        var etag = new ETag(Faker.Random.Hash());
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["custom_key"] = "custom_value",
            [TusAzureMetadata.UploadLengthKey] = "12345",
        };
        var properties = BlobsModelFactory.BlobProperties(contentLength: contentLength, eTag: etag, metadata: metadata);

        // when
        var file = TusAzureFile.FromBlobProperties(fileId, blobName, properties);

        // then
        file.FileId.Should().Be(fileId);
        file.BlobName.Should().Be(blobName);
        file.CurrentContentLength.Should().Be(contentLength);
        file.ETag.Should().Be(etag);
        file.Metadata.Should().NotBeNull();
    }

    [Fact]
    public void should_describe_a_created_blob_as_empty_with_its_creation_etag_and_headers()
    {
        // given
        var etag = new ETag(Faker.Random.Hash());
        var metadata = TusAzureMetadata.FromTus("filename dGVzdC5iaW4=");
        var headers = new BlobHttpHeaders
        {
            ContentType = "image/png",
            CacheControl = "no-cache",
            ContentEncoding = "gzip",
            ContentLanguage = "en",
            ContentDisposition = "inline",
            ContentHash = [1, 2, 3],
        };

        // when
        var file = TusAzureFile.Created("file-1", "prefix/file-1", etag, metadata, headers);

        // then - an empty blob with no committed block, and the headers a properties read would return
        file.FileId.Should().Be("file-1");
        file.BlobName.Should().Be("prefix/file-1");
        file.ETag.Should().Be(etag);
        file.CurrentContentLength.Should().Be(0);
        file.CommittedBlocks.Should().BeEmpty();
        file.PendingChunkLength.Should().BeNull();
        file.Metadata.Should().BeSameAs(metadata);
        file.HttpHeaders.Should().NotBeSameAs(headers);
        file.HttpHeaders.ContentType.Should().Be("image/png");
        file.HttpHeaders.CacheControl.Should().Be("no-cache");
        file.HttpHeaders.ContentEncoding.Should().Be("gzip");
        file.HttpHeaders.ContentLanguage.Should().Be("en");
        file.HttpHeaders.ContentDisposition.Should().Be("inline");
        file.HttpHeaders.ContentHash.Should().BeNull();
    }

    [Fact]
    public void should_expose_file_id()
    {
        // given
        var fileId = Faker.Random.Guid().ToString();
        var blobName = Faker.System.FileName();
        var properties = BlobsModelFactory.BlobProperties(
            contentLength: 100,
            eTag: new ETag("test"),
            metadata: _EmptyMetadata()
        );

        // when
        var file = TusAzureFile.FromBlobProperties(fileId, blobName, properties);

        // then
        file.FileId.Should().Be(fileId);
    }

    [Fact]
    public void should_expose_blob_name()
    {
        // given
        var fileId = Faker.Random.Guid().ToString();
        const string blobName = "uploads/2024/01/document.pdf";
        var properties = BlobsModelFactory.BlobProperties(
            contentLength: 100,
            eTag: new ETag("test"),
            metadata: _EmptyMetadata()
        );

        // when
        var file = TusAzureFile.FromBlobProperties(fileId, blobName, properties);

        // then
        file.BlobName.Should().Be(blobName);
    }

    [Fact]
    public void should_expose_current_content_length_from_properties()
    {
        // given
        const long contentLength = 1024L * 1024L * 5; // 5MB
        var properties = BlobsModelFactory.BlobProperties(
            contentLength: contentLength,
            eTag: new ETag("test"),
            metadata: _EmptyMetadata()
        );

        // when
        var file = TusAzureFile.FromBlobProperties("file-id", "blob-name", properties);

        // then
        file.CurrentContentLength.Should().Be(contentLength);
    }

    [Fact]
    public void should_expose_blob_etag()
    {
        // given
        var etag = new ETag("0x8DC12345ABCDEF");
        var properties = BlobsModelFactory.BlobProperties(contentLength: 100, eTag: etag, metadata: _EmptyMetadata());

        // when
        var file = TusAzureFile.FromBlobProperties("file-id", "blob-name", properties);

        // then
        file.ETag.Should().Be(etag);
    }

    [Fact]
    public void should_convert_metadata_from_azure_format()
    {
        // given
        var azureMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["filename"] = "test.txt",
            [TusAzureMetadata.UploadLengthKey] = "5000",
            [TusAzureMetadata.CreatedDateKey] = DateTimeOffset.UnixEpoch.ToString("O"),
        };
        var properties = BlobsModelFactory.BlobProperties(
            contentLength: 100,
            eTag: new ETag("test"),
            metadata: azureMetadata
        );

        // when
        var file = TusAzureFile.FromBlobProperties("file-id", "blob-name", properties);

        // then
        file.Metadata.Should().NotBeNull();
        file.Metadata.UploadLength.Should().Be(5000);
    }

    [Fact]
    public void should_handle_empty_metadata()
    {
        // given
        var properties = BlobsModelFactory.BlobProperties(
            contentLength: 100,
            eTag: new ETag("test"),
            metadata: _EmptyMetadata()
        );

        // when
        var file = TusAzureFile.FromBlobProperties("file-id", "blob-name", properties);

        // then
        file.Metadata.Should().NotBeNull();
        file.Metadata.ToAzure().Should().BeEmpty();
    }

    #endregion

    #region TusAzureFileWrapper - ITusFile Implementation

    [Fact]
    public void should_expose_id_from_azure_file()
    {
        // given
        var fileId = Faker.Random.Guid().ToString();
        var wrapper = _CreateWrapper(fileId);

        // when
        var id = wrapper.Id;

        // then
        id.Should().Be(fileId);
    }

    [Fact]
    public async Task should_get_metadata_dictionary()
    {
        // given - user metadata is stored as the raw Upload-Metadata string in a single entry
        var raw = $"filename {"document.pdf".ToBase64()},contenttype {"application/pdf".ToBase64()}";
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TusAzureMetadata.RawMetadataKey] = raw,
        };
        var wrapper = _CreateWrapper("file-id", metadata);

        // when
        var result = await wrapper.GetMetadataAsync(AbortToken);

        // then
        result.Should().NotBeNull();
        result.Should().ContainKey("filename");
        result.Should().ContainKey("contenttype");
        result["filename"].GetString(Encoding.UTF8).Should().Be("document.pdf");
        result["contenttype"].GetString(Encoding.UTF8).Should().Be("application/pdf");
    }

    [Fact]
    public async Task should_return_empty_metadata_when_no_user_metadata()
    {
        // given - only system metadata
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TusAzureMetadata.UploadLengthKey] = "12345",
            [TusAzureMetadata.CreatedDateKey] = DateTimeOffset.UnixEpoch.ToString("O"),
        };
        var wrapper = _CreateWrapper("file-id", metadata);

        // when
        var result = await wrapper.GetMetadataAsync(AbortToken);

        // then
        result.Should().NotBeNull();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task should_get_content_stream()
    {
        // given
        var contentBytes = Faker.Random.Bytes(1024);
        var contentStream = new MemoryStream(contentBytes);
        var (wrapper, blobClient) = _CreateWrapperWithMockedBlobClient("file-id");
        _SetupDownloadStreamingResponse(blobClient, contentStream);

        // when
        await using var result = await wrapper.GetContentAsync(AbortToken);

        // then
        await using var read = new MemoryStream();
        await result.CopyToAsync(read, AbortToken);
        read.ToArray().Should().Equal(contentBytes);
    }

    [Fact]
    public async Task should_pass_cancellation_token_to_blob_client()
    {
        // given
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        var (wrapper, blobClient) = _CreateWrapperWithMockedBlobClient("file-id");
        _SetupDownloadStreamingResponse(blobClient, new MemoryStream());

        // when
        _ = await wrapper.GetContentAsync(token);

        // then
        await blobClient.Received(1).DownloadStreamingAsync(cancellationToken: token);
    }

    [Fact]
    public async Task should_throw_when_download_fails()
    {
        // given
        var fileId = Faker.Random.Guid().ToString();
        var expectedException = new RequestFailedException("Blob not found");
        var (wrapper, blobClient) = _CreateWrapperWithMockedBlobClient(fileId);
        blobClient
            .DownloadStreamingAsync(cancellationToken: Arg.Any<CancellationToken>())
            .ThrowsAsync(expectedException);

        // when
        var act = async () => await wrapper.GetContentAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<RequestFailedException>().WithMessage("Blob not found");
    }

    [Fact]
    public void should_implement_itus_file_interface()
    {
        // given
        var wrapper = _CreateWrapper("file-id");

        // then
        wrapper.Should().BeAssignableTo<ITusFile>();
    }

    #endregion

    #region Helpers

    private static Dictionary<string, string> _EmptyMetadata()
    {
        return [];
    }

    private static ITusFile _CreateWrapper(string fileId, IDictionary<string, string>? metadata = null)
    {
        metadata ??= _EmptyMetadata();
        var properties = BlobsModelFactory.BlobProperties(
            contentLength: 100,
            eTag: new ETag("test"),
            metadata: metadata
        );
        var azureFile = TusAzureFile.FromBlobProperties(fileId, "blob-name", properties);

        // Create a real BlobClient with a fake URI (won't be used for actual calls in these tests)
        var blobClient = new BlobClient(new Uri("https://test.blob.core.windows.net/container/blob"));
        var logger = Substitute.For<ILogger>();

        // Use reflection to create TusAzureFileWrapper since it's internal
        var wrapperType = typeof(TusAzureFile).Assembly.GetType("Headless.Tus.Models.TusAzureFileWrapper")!;
        return (ITusFile)Activator.CreateInstance(wrapperType, azureFile, blobClient, logger)!;
    }

    private static (ITusFile wrapper, BlobClient blobClient) _CreateWrapperWithMockedBlobClient(
        string fileId,
        IDictionary<string, string>? metadata = null
    )
    {
        metadata ??= _EmptyMetadata();
        var properties = BlobsModelFactory.BlobProperties(
            contentLength: 100,
            eTag: new ETag("test"),
            metadata: metadata
        );
        var azureFile = TusAzureFile.FromBlobProperties(fileId, "blob-name", properties);

        // BlobClient has virtual methods that can be mocked
        var blobClient = Substitute.For<BlobClient>();
        var logger = Substitute.For<ILogger>();

        // Use reflection to create TusAzureFileWrapper since it's internal
        var wrapperType = typeof(TusAzureFile).Assembly.GetType("Headless.Tus.Models.TusAzureFileWrapper")!;
        var wrapper = (ITusFile)Activator.CreateInstance(wrapperType, azureFile, blobClient, logger)!;

        return (wrapper, blobClient);
    }

    private static void _SetupDownloadStreamingResponse(BlobClient blobClient, Stream contentStream)
    {
        var downloadStreamingResult = BlobsModelFactory.BlobDownloadStreamingResult(
            content: contentStream,
            details: BlobsModelFactory.BlobDownloadDetails(contentLength: contentStream.Length)
        );

        var response = Substitute.For<Response<BlobDownloadStreamingResult>>();
        response.Value.Returns(downloadStreamingResult);

        blobClient
            .DownloadStreamingAsync(cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(response));
    }

    #endregion
}
