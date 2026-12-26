// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml.Linq;
using Headless.Blobs;
using Headless.DataProtection;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class BlobStorageDataProtectionXmlRepositoryTests : TestBase
{
    #region Constructor Tests

    [Fact]
    public void should_throw_when_storage_null()
    {
        var act = () => new BlobStorageDataProtectionXmlRepository(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("storage");
    }

    [Fact]
    public void should_use_null_logger_when_factory_null()
    {
        var sut = new BlobStorageDataProtectionXmlRepository(_StorageWithBlobs(), loggerFactory: null);

        // Should not throw when called without logger factory
        var act = sut.GetAllElements;
        act.Should().NotThrow();
    }

    [Fact]
    public void should_create_logger_from_factory()
    {
        var storage = Substitute.For<IBlobStorage>();
        var loggerFactory = Substitute.For<ILoggerFactory>();
        var logger = Substitute.For<ILogger>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);

        _ = new BlobStorageDataProtectionXmlRepository(storage, loggerFactory);

        loggerFactory.Received(1).CreateLogger(typeof(BlobStorageDataProtectionXmlRepository).FullName!);
    }

    #endregion

    #region GetAllElements Tests

    [Fact]
    public void should_return_empty_when_no_files()
    {
        var result = new BlobStorageDataProtectionXmlRepository(_StorageWithBlobs()).GetAllElements();

        result.Should().BeEmpty();
    }

    [Fact]
    public void should_return_all_xml_elements()
    {
        var storage = _StorageWithBlobs("key1.xml", "key2.xml", "key3.xml");
        _StubDownload(storage, "key1.xml", "<key id=\"1\"/>");
        _StubDownload(storage, "key2.xml", "<key id=\"2\"/>");
        _StubDownload(storage, "key3.xml", "<key id=\"3\"/>");

        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        result.Should().HaveCount(3);
    }

    [Fact]
    public void should_skip_files_that_fail_to_download()
    {
        var storage = _StorageWithBlobs("key1.xml", "key2.xml", "key3.xml");
        _StubDownload(storage, "key1.xml", "<key id=\"1\"/>");
        storage
            .OpenReadStreamAsync(Arg.Is<BlobLocation>(l => l.Path == "key2.xml"), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<BlobDownloadResult?>(null)); // Download fails
        _StubDownload(storage, "key3.xml", "<key id=\"3\"/>");

        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        result.Should().HaveCount(2);
        result.Select(x => x.Attribute("id")?.Value).Should().BeEquivalentTo(["1", "3"]);
    }

    [Fact]
    public async Task should_load_elements_from_data_protection_container()
    {
        var storage = _StorageWithBlobs();
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        _ = sut.GetAllElements();

        await storage
            .Received(1)
            .ListAsync(Arg.Is<BlobQuery>(q => q.Container == "DataProtection"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_filter_by_xml_extension()
    {
        // The *.xml filter is now a client-side glob over the listing; non-xml blobs are not loaded.
        var storage = _StorageWithBlobs("key.xml", "ignore.txt");
        _StubDownload(storage, "key.xml", "<key id=\"1\"/>");

        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        result.Should().ContainSingle();
        await storage
            .DidNotReceive()
            .OpenReadStreamAsync(Arg.Is<BlobLocation>(l => l.Path == "ignore.txt"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void should_parse_xml_content_correctly()
    {
        const string xmlContent = """
            <key id="test-123" version="1">
              <creationDate>2026-01-01T00:00:00Z</creationDate>
              <encryptedKey>base64data</encryptedKey>
            </key>
            """;

        var storage = _StorageWithBlobs("test-key.xml");
        _StubDownload(storage, "test-key.xml", xmlContent);

        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        var element = result.Should().ContainSingle().Which;
        element.Name.LocalName.Should().Be("key");
        element.Attribute("id")!.Value.Should().Be("test-123");
        element.Attribute("version")!.Value.Should().Be("1");
        element.Element("creationDate")!.Value.Should().Be("2026-01-01T00:00:00Z");
        element.Element("encryptedKey")!.Value.Should().Be("base64data");
    }

    [Fact]
    public void should_skip_malformed_xml_files_gracefully()
    {
        var storage = _StorageWithBlobs("valid.xml", "malformed.xml", "also-valid.xml");
        _StubDownload(storage, "valid.xml", "<key id=\"1\"/>");
        _StubDownload(storage, "malformed.xml", "<key id='unclosed'><broken");
        _StubDownload(storage, "also-valid.xml", "<key id=\"3\"/>");

        // Malformed XML is caught per-blob; valid blobs are still returned
        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        result.Should().HaveCount(2);
        result.Select(x => x.Attribute("id")?.Value).Should().BeEquivalentTo(["1", "3"]);
    }

    [Fact]
    public void should_propagate_io_exception_when_reading_key_blob_stream_fails()
    {
        var storage = _StorageWithBlobs("valid.xml", "broken-read.xml");
        _StubDownload(storage, "valid.xml", "<key id=\"1\"/>");
        var failingStream = new FailingReadStream(new IOException("Simulated stream read failure"));
        storage
            .OpenReadStreamAsync(
                Arg.Is<BlobLocation>(location => location.Path == "broken-read.xml"),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                ValueTask.FromResult<BlobDownloadResult?>(new BlobDownloadResult(failingStream, "broken-read.xml"))
            );
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = sut.GetAllElements;

        act.Should().Throw<IOException>().WithMessage("Simulated stream read failure");
        failingStream.IsDisposed.Should().BeTrue();
    }

    [Theory]
    [InlineData("empty.xml", "")]
    [InlineData(
        "xxe.xml",
        """
        <?xml version="1.0"?>
        <!DOCTYPE key [
          <!ENTITY xxe SYSTEM "file:///etc/passwd">
        ]>
        <key id="malicious">&xxe;</key>
        """
    )]
    public void should_skip_empty_or_dtd_xml_files(string fileName, string xmlContent)
    {
        var storage = _StorageWithBlobs(fileName);
        _StubDownload(storage, fileName, xmlContent);

        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        result.Should().BeEmpty();
    }

    [Fact]
    public void should_load_xml_blob_at_exact_byte_limit()
    {
        var storage = _StorageWithBlobs("exact.xml");
        _StubDownload(
            storage,
            "exact.xml",
            _CreateXmlWithByteLength(BlobStorageDataProtectionXmlRepository.MaxXmlBlobSizeBytes)
        );

        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        result.Should().ContainSingle().Which.Name.LocalName.Should().Be("key");
    }

    [Fact]
    public void should_fail_entire_load_when_actual_blob_bytes_exceed_limit_despite_small_listed_size()
    {
        var storage = _StorageWithBlobs([_CreateBlobInfo("valid.xml"), _CreateBlobInfo("oversized.xml", size: 1)]);
        _StubDownload(storage, "valid.xml", "<key id=\"valid\"/>");
        var oversizedStream = new TrackingMemoryStream(
            Encoding.UTF8.GetBytes(
                _CreateXmlWithByteLength(BlobStorageDataProtectionXmlRepository.MaxXmlBlobSizeBytes + 1)
            )
        );
        var oversizedDownload = new BlobDownloadResult(oversizedStream, "oversized.xml");
        storage
            .OpenReadStreamAsync(
                Arg.Is<BlobLocation>(location => location.Path == "oversized.xml"),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<BlobDownloadResult?>(oversizedDownload));
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = sut.GetAllElements;

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{BlobStorageDataProtectionXmlRepository.MaxXmlBlobSizeBytes:N0}-byte limit*");
        oversizedStream.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void should_fail_entire_load_when_xml_blob_count_exceeds_limit()
    {
        var blobs = Enumerable
            .Range(0, BlobStorageDataProtectionXmlRepository.MaxXmlElementCount + 1)
            .Select(index => $"key-{index}.xml")
            .ToArray();
        var storage = _StorageWithBlobs(blobs);
        storage
            .OpenReadStreamAsync(default!, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromResult<BlobDownloadResult?>(null));
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = sut.GetAllElements;

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{BlobStorageDataProtectionXmlRepository.MaxXmlElementCount:N0} XML blob limit*");
    }

    [Fact]
    public void should_fail_entire_load_when_actual_aggregate_xml_bytes_exceed_limit()
    {
        var exactLimitXml = _CreateXmlWithByteLength(BlobStorageDataProtectionXmlRepository.MaxXmlBlobSizeBytes);
        const int blobCount =
            (
                BlobStorageDataProtectionXmlRepository.MaxAggregateXmlBytes
                / BlobStorageDataProtectionXmlRepository.MaxXmlBlobSizeBytes
            ) + 1;
        var blobs = Enumerable.Range(0, blobCount).Select(index => $"key-{index}.xml").ToArray();
        var storage = _StorageWithBlobs(blobs);
        storage.OpenReadStreamAsync(default!, AbortToken).ReturnsForAnyArgs(_ => _CreateDownloadResult(exactLimitXml));
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = sut.GetAllElements;

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*{BlobStorageDataProtectionXmlRepository.MaxAggregateXmlBytes:N0}-byte aggregate XML limit*"
            );
    }

    #endregion

    #region StoreElement Tests

    [Fact]
    public void should_throw_when_element_null()
    {
        var sut = new BlobStorageDataProtectionXmlRepository(Substitute.For<IBlobStorage>());

        var act = () => sut.StoreElement(null!, "test");

        act.Should().Throw<ArgumentNullException>().WithParameterName("element");
    }

    [Fact]
    public async Task should_upload_friendly_name_to_data_protection_container()
    {
        var storage = Substitute.For<IBlobStorage>();
        _StubUpload(storage);
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        sut.StoreElement(_TestKey(), "key-123");

        await _AssertUploadedAsync(storage, new BlobLocation("DataProtection", "key-123.xml"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void should_generate_guid_when_friendly_name_missing(string? friendlyName)
    {
        var storage = Substitute.For<IBlobStorage>();
        string? capturedFileName = null;
        _StubUpload(storage, (location, _) =>
        {
            capturedFileName = location.Path;
            return ValueTask.CompletedTask;
        });

        new BlobStorageDataProtectionXmlRepository(storage).StoreElement(_TestKey(), friendlyName);

        capturedFileName.Should().NotBeNull();
        capturedFileName.Should().EndWith(".xml");
        // Should be a valid GUID without dashes (32 chars) + ".xml" (4 chars)
        capturedFileName.Should().HaveLength(36);
        Guid.TryParse(capturedFileName![..^4], out _).Should().BeTrue();
    }

    [Fact]
    public async Task should_upload_without_creating_the_container_when_a_manager_is_wired()
    {
        // The running host never creates shared resources; 'resources provision' owns the container.
        var storage = Substitute.For<IBlobStorage>();
        _StubUpload(storage);
        var manager = Substitute.For<IBlobContainerManager>();
        var sut = new BlobStorageDataProtectionXmlRepository(storage, manager);

        sut.StoreElement(_TestKey(), "test-key");

        await _AssertUploadedAsync(storage, new BlobLocation("DataProtection", "test-key.xml"));
        manager.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void should_save_xml_without_formatting()
    {
        var storage = Substitute.For<IBlobStorage>();
        byte[]? capturedBytes = null;
        _StubUpload(storage, async (_, stream) =>
        {
            await using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, AbortToken);
            capturedBytes = ms.ToArray();
        });
        var element = new XElement("key", new XAttribute("id", "test"), new XElement("child", "value"));

        new BlobStorageDataProtectionXmlRepository(storage).StoreElement(element, "test-key");

        capturedBytes.Should().NotBeNull();
        var xmlString = Encoding.UTF8.GetString(capturedBytes!);
        // DisableFormatting means no extra whitespace/newlines between elements
        xmlString.Should().NotContain("\n  ");
        xmlString.Should().Contain("<key id=\"test\"><child>value</child></key>");
    }

    [Fact]
    public void should_retry_on_io_exception()
    {
        var storage = Substitute.For<IBlobStorage>();
        var callCount = 0;
        _StubUpload(storage, (_, _) =>
        {
            if (++callCount == 1)
            {
                throw new IOException("Simulated transient failure");
            }

            return ValueTask.CompletedTask;
        });

        new BlobStorageDataProtectionXmlRepository(storage).StoreElement(_TestKey(), "test-key");

        callCount.Should().Be(2);
    }

    [Fact]
    public void should_wrap_terminal_store_failure_naming_the_container_and_resources_provision()
    {
        // Retries exhausted on a transient-shaped failure → the surfaced exception names the container and the
        // provision step, with the original backend exception preserved as the inner.
        var storage = Substitute.For<IBlobStorage>();
        _StubUploadFailure(storage, new IOException("Simulated persistent failure"));
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = () => sut.StoreElement(_TestKey(), "test-key");

        _AssertWrappedStoreFailure<IOException>(act);
    }

    [Fact]
    public async Task should_wrap_non_retried_store_failure_with_container_context()
    {
        // A non-transient failure is not retried (the predicate only covers IOException/HttpRequestException)
        // but is still wrapped with the container and remediation context.
        var storage = Substitute.For<IBlobStorage>();
        _StubUploadFailure(storage, new NotSupportedException("Simulated non-transient failure"));
        var sut = new BlobStorageDataProtectionXmlRepository(storage, Substitute.For<IBlobContainerManager>());

        var act = () => sut.StoreElement(_TestKey(), "test-key");

        _AssertWrappedStoreFailure<NotSupportedException>(act);
        await storage.ReceivedWithAnyArgs(1).UploadAsync(default!, default!, null, null, AbortToken);
    }

    [Fact]
    public void should_wrap_backend_timeout_on_store_element_with_container_context()
    {
        // StoreElement takes no caller token, so a TaskCanceledException from an HttpClient or SDK timeout is a
        // backend failure rather than caller cancellation and must carry the container and remediation context.
        var storage = Substitute.For<IBlobStorage>();
        _StubUploadFailure(storage, new TaskCanceledException("Simulated backend timeout"));
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = () => sut.StoreElement(_TestKey(), "test-key");

        _AssertWrappedStoreFailure<TaskCanceledException>(act);
    }

    [Theory]
    [InlineData("../../../etc/passwd")]
    [InlineData("..\\..\\Windows\\System32\\config")]
    [InlineData("foo/../bar/../../../secret")]
    public void should_reject_path_traversal_friendly_names(string maliciousFriendlyName)
    {
        // Path traversal is now rejected at the BlobLocation boundary (the repository constructs a
        // BlobLocation, whose constructor validates the key) rather than being passed through to storage.
        var storage = Substitute.For<IBlobStorage>();
        _StubUpload(storage);
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = () => sut.StoreElement(_TestKey(), maliciousFriendlyName);

        act.Should().Throw<ArgumentException>();
    }

    #endregion

    #region ProbeWriteAccessAsync Tests

    [Fact]
    public async Task should_upload_then_delete_sentinel_when_probing_write_access()
    {
        // The opt-in write probe exercises the write path the key writes use: upload the reserved sentinel, then
        // delete it. It never creates the container.
        var storage = Substitute.For<IBlobStorage>();
        var manager = Substitute.For<IBlobContainerManager>();
        var calls = new List<string>();

        _StubUpload(storage, (_, _) =>
        {
            calls.Add("upload");
            return ValueTask.CompletedTask;
        });
        storage
            .DeleteAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                calls.Add("delete");
                return ValueTask.FromResult(true);
            });

        var sut = new BlobStorageDataProtectionXmlRepository(storage, manager);

        await sut.ProbeWriteAccessAsync(AbortToken);

        calls.Should().Equal("upload", "delete");
        manager.ReceivedCalls().Should().BeEmpty();
        var probeLocation = new BlobLocation(
            "DataProtection",
            BlobStorageDataProtectionXmlRepository.WriteProbeBlobName
        );
        await _AssertUploadedAsync(storage, probeLocation);
        await storage
            .Received(1)
            .DeleteAsync(
                Arg.Is<BlobLocation>(l => l.Path == BlobStorageDataProtectionXmlRepository.WriteProbeBlobName),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_exclude_write_probe_sentinel_from_get_all_elements()
    {
        // A crash between the probe's upload and delete leaves the sentinel behind; the key-ring load must
        // neither read it nor warn about it.
        var storage = _StorageWithBlobs("key1.xml", BlobStorageDataProtectionXmlRepository.WriteProbeBlobName);
        _StubDownload(storage, "key1.xml", "<key id=\"1\"/>");

        var result = new BlobStorageDataProtectionXmlRepository(storage).GetAllElements();

        result.Should().ContainSingle().Which.Attribute("id")!.Value.Should().Be("1");
        await storage
            .DidNotReceive()
            .OpenReadStreamAsync(
                Arg.Is<BlobLocation>(l => l.Path == BlobStorageDataProtectionXmlRepository.WriteProbeBlobName),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_wrap_terminal_write_probe_failure_with_container_context()
    {
        // The probe reuses the write path's terminal wrap: container named, manager context, original as inner.
        var storage = Substitute.For<IBlobStorage>();
        _StubUploadFailure(storage, new NotSupportedException("Simulated lost write access"));
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = async () => await sut.ProbeWriteAccessAsync(AbortToken);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*'DataProtection'*")
            .WithMessage("*resources provision -k DataProtectionKeys*")
            .WithInnerException<InvalidOperationException, NotSupportedException>();
    }

    [Fact]
    public async Task should_wrap_backend_timeout_on_write_probe_with_container_context()
    {
        // When the caller's token is not cancelled, a TaskCanceledException from the storage client is an internal
        // timeout and must be wrapped with the container and remediation context.
        var storage = Substitute.For<IBlobStorage>();
        _StubUploadFailure(storage, new TaskCanceledException("Simulated backend timeout"));
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var act = async () => await sut.ProbeWriteAccessAsync(AbortToken);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*'DataProtection'*")
            .WithMessage("*resources provision -k DataProtectionKeys*")
            .WithInnerException<InvalidOperationException, TaskCanceledException>();
    }

    [Fact]
    public async Task should_propagate_caller_cancellation_on_write_probe()
    {
        var storage = Substitute.For<IBlobStorage>();
        storage
            .UploadAsync(default!, default!, null, null, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            });
        var sut = new BlobStorageDataProtectionXmlRepository(storage);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await sut.ProbeWriteAccessAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #endregion

    #region CountKeyBlobsAsync Tests

    [Theory]
    [InlineData("key1.xml," + BlobStorageDataProtectionXmlRepository.WriteProbeBlobName + ",key2.xml", 10, 2)]
    [InlineData("key1.xml,key2.xml", 1, 1)]
    [InlineData("", 1, 0)]
    public async Task should_count_key_blobs_without_downloading(string blobKeysCsv, int maxCount, int expectedCount)
    {
        var blobKeys = string.IsNullOrEmpty(blobKeysCsv) ? [] : blobKeysCsv.Split(',');
        var storage = _StorageWithBlobs(blobKeys);
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var count = await sut.CountKeyBlobsAsync(maxCount, AbortToken);

        count.Should().Be(expectedCount);
        await storage.DidNotReceiveWithAnyArgs().OpenReadStreamAsync(default!, AbortToken);
    }

    #endregion

    #region Thread Safety Tests

    [Fact]
    public async Task should_handle_concurrent_get_all_elements_calls()
    {
        var storage = _StorageWithBlobs("key1.xml");
        _StubDownload(storage, "key1.xml", "<key id=\"1\"/>");
        var sut = new BlobStorageDataProtectionXmlRepository(storage);

        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(sut.GetAllElements, AbortToken)).ToList();

        var results = await Task.WhenAll(tasks);

        results.Should().AllSatisfy(result => result.Should().ContainSingle());
    }

    #endregion

    #region Helper Methods

    private static XElement _TestKey() => new("key", new XAttribute("id", "test"));

    private static IBlobStorage _StorageWithBlobs(params string[] blobKeys)
    {
        return _StorageWithBlobs(blobKeys.Select(key => _CreateBlobInfo(key)).ToArray());
    }

    private static IBlobStorage _StorageWithBlobs(IReadOnlyList<BlobInfo> blobs)
    {
        var storage = Substitute.For<IBlobStorage>();
        var page = blobs.Count == 0 ? BlobPage.Empty : new BlobPage(blobs, null);
        storage.ListAsync(default!, AbortToken).ReturnsForAnyArgs(ValueTask.FromResult(page));

        return storage;
    }

    private static void _StubUpload(IBlobStorage storage, Func<BlobLocation, Stream, ValueTask>? handler = null)
    {
        if (handler is null)
        {
            storage.UploadAsync(default!, default!, null, null, AbortToken).ReturnsForAnyArgs(ValueTask.CompletedTask);
        }
        else
        {
            storage
                .UploadAsync(default!, default!, null, null, AbortToken)
                .ReturnsForAnyArgs(info => handler(info.ArgAt<BlobLocation>(0), info.ArgAt<Stream>(1)));
        }
    }

    private static void _StubUploadFailure(IBlobStorage storage, Exception exception)
    {
        storage.UploadAsync(default!, default!, null, null, AbortToken).ReturnsForAnyArgs(_ => throw exception);
    }

    private static void _StubDownload(IBlobStorage storage, string path, string xmlContent)
    {
        storage
            .OpenReadStreamAsync(Arg.Is<BlobLocation>(l => l.Path == path), Arg.Any<CancellationToken>())
            .Returns(_ => _CreateDownloadResult(xmlContent));
    }

    private static async Task _AssertUploadedAsync(IBlobStorage storage, BlobLocation location)
    {
        await storage
            .Received(1)
            .UploadAsync(
                location,
                Arg.Any<Stream>(),
                Arg.Any<string?>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    private static void _AssertWrappedStoreFailure<TInner>(Action act)
        where TInner : Exception
    {
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*'DataProtection'*")
            .WithMessage("*resources provision -k DataProtectionKeys*")
            .WithInnerException<TInner>();
    }

    private static BlobInfo _CreateBlobInfo(string blobKey, long size = 100)
    {
        return new BlobInfo
        {
            BlobKey = blobKey,
            Created = DateTimeOffset.UnixEpoch,
            Modified = DateTimeOffset.UnixEpoch,
            Size = size,
        };
    }

    private static string _CreateXmlWithByteLength(int byteLength)
    {
        const string prefix = "<key>";
        const string suffix = "</key>";
        var markupBytes = Encoding.UTF8.GetByteCount(prefix) + Encoding.UTF8.GetByteCount(suffix);

        return $"{prefix}{new string('x', byteLength - markupBytes)}{suffix}";
    }

    private static ValueTask<BlobDownloadResult?> _CreateDownloadResult(string xmlContent)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(xmlContent));

        var blobDownloadResult = new BlobDownloadResult(stream, "test.xml");

        return ValueTask.FromResult<BlobDownloadResult?>(blobDownloadResult);
    }

    private sealed class TrackingMemoryStream(byte[] buffer) : MemoryStream(buffer)
    {
        public bool IsDisposed { get; private set; }

        public override ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FailingReadStream(Exception failure) : Stream
    {
        public bool IsDisposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    #endregion
}
