// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Testing.Tests;

namespace Tests;

public sealed class BlobStorageExtensionsTests : TestBase
{
    private readonly IBlobStorage _storage = Substitute.For<IBlobStorage>();

    protected override async ValueTask DisposeAsyncCore()
    {
        await _storage.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    private static BlobInfo _Blob(string key) =>
        new()
        {
            BlobKey = key,
            Created = DateTimeOffset.UtcNow,
            Modified = DateTimeOffset.UtcNow,
            Size = 0,
        };

    private void _ArrangeSinglePage(params string[] keys)
    {
        _storage.ListAsync(default!, AbortToken).ReturnsForAnyArgs(new BlobPage([.. keys.Select(_Blob)], null));
    }

    private void _ArrangeTwoPages(string[] page1Keys, string[] page2Keys, string token = "page-2")
    {
        _storage
            .ListAsync(Arg.Is<BlobQuery>(q => q.ContinuationToken == null), Arg.Any<CancellationToken>())
            .Returns(new BlobPage([.. page1Keys.Select(_Blob)], token));
        _storage
            .ListAsync(Arg.Is<BlobQuery>(q => q.ContinuationToken == token), Arg.Any<CancellationToken>())
            .Returns(new BlobPage([.. page2Keys.Select(_Blob)], null));
    }

    private static async Task<List<BlobInfo>> _CollectAsync(IAsyncEnumerable<BlobInfo> source)
    {
        List<BlobInfo> collected = [];

        await foreach (var blob in source.WithCancellation(AbortToken))
        {
            collected.Add(blob);
        }

        return collected;
    }

    #region GetBlobsAsync (streaming) Tests

    [Fact]
    public async Task should_stream_across_pages_when_continuation_token_present()
    {
        _ArrangeTwoPages(["file1.txt", "file2.txt"], ["file3.txt"]);

        var collected = await _CollectAsync(_storage.GetBlobsAsync(new BlobQuery("bucket"), AbortToken));

        collected.Select(b => b.BlobKey).Should().BeEquivalentTo(["file1.txt", "file2.txt", "file3.txt"]);
    }

    [Fact]
    public async Task should_carry_prefix_and_page_size_into_next_page_query()
    {
        _ArrangeTwoPages(["logs/file1.txt"], ["logs/file2.txt"]);

        _ = await _CollectAsync(_storage.GetBlobsAsync(new BlobQuery("bucket", "logs/", pageSize: 50), AbortToken));

        await _storage
            .Received(1)
            .ListAsync(
                Arg.Is<BlobQuery>(q =>
                    q.ContinuationToken == "page-2"
                    && q.Prefix == "logs/"
                    && q.PageSize == 50
                    && q.Container == "bucket"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    #endregion

    #region GetBlobsAsync (glob filter) Tests

    [Fact]
    public async Task should_filter_to_matching_keys_when_glob_pattern_provided()
    {
        _ArrangeSinglePage("a.txt", "b.json", "c.txt");

        var collected = await _CollectAsync(_storage.GetBlobsAsync(new BlobQuery("bucket"), "*.txt", AbortToken));

        collected.Select(b => b.BlobKey).Should().BeEquivalentTo(["a.txt", "c.txt"]);
    }

    [Theory]
    [InlineData("logs/", null, "logs/2026/*.txt", "logs/2026/")]
    [InlineData("logs/2026/", null, "logs/*.txt", "logs/2026/")]
    [InlineData("logs/", "token-1", "logs/2026/*.txt", "logs/")]
    public async Task should_resolve_pushed_prefix_when_glob_and_query_combine(
        string queryPrefix,
        string? continuationToken,
        string globPattern,
        string expectedPrefix
    )
    {
        _ArrangeSinglePage("logs/2026/a.txt", "logs/2026/b.json");

        var collected = await _CollectAsync(
            _storage.GetBlobsAsync(
                new BlobQuery("bucket", queryPrefix, continuationToken: continuationToken),
                globPattern,
                AbortToken
            )
        );

        collected.Select(b => b.BlobKey).Should().BeEquivalentTo(["logs/2026/a.txt"]);
        await _storage
            .Received(1)
            .ListAsync(
                Arg.Is<BlobQuery>(q =>
                    q.Container == "bucket"
                    && q.Prefix == expectedPrefix
                    && q.PageSize == 100
                    && q.ContinuationToken == continuationToken
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_enumerate_when_query_prefix_and_glob_literal_prefix_are_incompatible()
    {
        var collected = await _CollectAsync(
            _storage.GetBlobsAsync(new BlobQuery("bucket", "logs/"), "images/*.txt", AbortToken)
        );

        collected.Should().BeEmpty();
        await _storage.DidNotReceiveWithAnyArgs().ListAsync(default!, AbortToken);
    }

    #endregion

    #region GetBlobsListAsync Tests

    [Fact]
    public async Task should_collect_all_pages_when_materializing_list()
    {
        _ArrangeTwoPages(["file1.txt", "file2.txt"], ["file3.txt"]);

        var result = await _storage.GetBlobsListAsync(new BlobQuery("bucket"), cancellationToken: AbortToken);

        result.Select(b => b.BlobKey).Should().BeEquivalentTo(["file1.txt", "file2.txt", "file3.txt"]);
    }

    [Fact]
    public async Task should_respect_limit_when_materializing_list()
    {
        _ArrangeTwoPages(["file1.txt", "file2.txt"], ["file3.txt"]);

        var result = await _storage.GetBlobsListAsync(new BlobQuery("bucket"), limit: 2, cancellationToken: AbortToken);

        result.Should().HaveCount(2);
        await _storage
            .DidNotReceive()
            .ListAsync(Arg.Is<BlobQuery>(q => q.ContinuationToken == "page-2"), Arg.Any<CancellationToken>());
    }

    #endregion

    #region UploadContentAsync Tests

    [Theory]
    [InlineData("Hello, World!")]
    [InlineData(null)]
    public async Task should_upload_string_content(string? contents)
    {
        var location = new BlobLocation("bucket", "test.txt");

        await _storage.UploadContentAsync(location, contents, AbortToken);

        await _storage.Received(1).UploadAsync(location, Arg.Any<Stream>(), null, null, AbortToken);
    }

    [Fact]
    public async Task should_pass_metadata_when_uploading_string_with_metadata()
    {
        var location = new BlobLocation("bucket", "test.txt");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["type"] = "text" };

        await _storage.UploadContentAsync(location, "content", metadata, AbortToken);

        await _storage
            .Received(1)
            .UploadAsync(
                location,
                Arg.Any<Stream>(),
                Arg.Any<string?>(),
                Arg.Is<IReadOnlyDictionary<string, string>>(m => m["type"] == "text"),
                AbortToken
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_upload_typed_json_content(bool hasValue)
    {
        var location = new BlobLocation("bucket", "data.json");
        var contents = hasValue ? new TestData { Name = "Test", Value = 42 } : null;

        await _storage.UploadContentAsync(location, contents, AbortToken);

        await _storage.Received(1).UploadAsync(location, Arg.Any<Stream>(), null, null, AbortToken);
    }

    [Fact]
    public async Task should_use_provided_options_when_custom_json_options_provided()
    {
        var location = new BlobLocation("bucket", "data.json");
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        await _storage.UploadContentAsync(location, new TestData { Name = "Test", Value = 42 }, options, AbortToken);

        await _storage.Received(1).UploadAsync(location, Arg.Any<Stream>(), null, null, AbortToken);
    }

    [Fact]
    public async Task should_use_json_type_info_for_aot_when_type_info_provided()
    {
        var location = new BlobLocation("bucket", "data.json");

        await _storage.UploadContentAsync(
            location,
            new TestData { Name = "AOT Test", Value = 100 },
            TestDataJsonContext.Default.TestData,
            AbortToken
        );

        await _storage.Received(1).UploadAsync(location, Arg.Any<Stream>(), null, null, AbortToken);
    }

    #endregion

    #region GetBlobContentAsync Tests

    [Fact]
    public async Task should_return_null_when_blob_not_found()
    {
        var location = new BlobLocation("bucket", "nonexistent.txt");
        // ReSharper disable once NotDisposedResource
        _storage.OpenReadStreamAsync(location, AbortToken).Returns((BlobDownloadResult?)null);

        (await _storage.GetBlobContentAsync(location, AbortToken)).Should().BeNull();
        (await _storage.GetBlobContentAsync<TestData>(location, cancellationToken: AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_read_string_content_when_blob_exists()
    {
        var location = new BlobLocation("bucket", "test.txt");
        await using var stream = new MemoryStream("Hello, World!"u8.ToArray());
        await using var downloadResult = new BlobDownloadResult(stream, "test.txt");
        // ReSharper disable once NotDisposedResource
        _storage.OpenReadStreamAsync(location, AbortToken).Returns(downloadResult);

        (await _storage.GetBlobContentAsync(location, AbortToken)).Should().Be("Hello, World!");
    }

    #endregion

    #region UploadContentAsync / GetBlobContentAsync round-trip Tests

    [Fact]
    public async Task should_round_trip_string_and_json_content_through_in_memory_storage()
    {
        await using var storage = new InMemoryBlobStorage();
        var textLocation = new BlobLocation("bucket", "round/trip.txt");
        var jsonLocation = new BlobLocation("bucket", "round/data.json");
        var payload = new TestData { Name = "RoundTrip", Value = 7 };

        await storage.UploadContentAsync(textLocation, "Round-trip UTF-8 ✓", AbortToken);
        await storage.UploadContentAsync(jsonLocation, payload, TestDataJsonContext.Default.TestData, AbortToken);

        (await storage.GetBlobContentAsync(textLocation, AbortToken)).Should().Be("Round-trip UTF-8 ✓");
        (await storage.GetBlobContentAsync(jsonLocation, TestDataJsonContext.Default.TestData, AbortToken))
            .Should()
            .BeEquivalentTo(payload);
    }

    #endregion

    #region GetBlobContentAsync<T> (JSON) Tests

    [Theory]
    [InlineData(false, false, """{"Name":"Deserialized","Value":99}""", "Deserialized", 99)]
    [InlineData(false, true, """{"Name":"Rewound","Value":47}""", "Rewound", 47)]
    [InlineData(true, false, """{"Name":"AOT","Value":123}""", "AOT", 123)]
    [InlineData(true, true, """{"Name":"GeneratedRewound","Value":53}""", "GeneratedRewound", 53)]
    public async Task should_deserialize_seekable_json_content(
        bool useTypeInfo,
        bool advanceToEnd,
        string json,
        string expectedName,
        int expectedValue
    )
    {
        var location = new BlobLocation("bucket", "data.json");
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        if (advanceToEnd)
        {
            stream.Position = stream.Length;
        }

        await using var downloadResult = new BlobDownloadResult(stream, "data.json");
        // ReSharper disable once NotDisposedResource
        _storage.OpenReadStreamAsync(location, AbortToken).Returns(downloadResult);

        var result = useTypeInfo
            ? await _storage.GetBlobContentAsync(location, TestDataJsonContext.Default.TestData, AbortToken)
            : await _storage.GetBlobContentAsync<TestData>(location, cancellationToken: AbortToken);

        result.Should().BeEquivalentTo(new TestData { Name = expectedName, Value = expectedValue });
    }

#pragma warning disable CA2000 // GetBlobContentAsync takes ownership of each download result; these tests assert that it disposes the stream on every exit path.
    [Theory]
    [InlineData("reflection", """{"Name":"Streamed","Value":17}""", "Streamed", 17)]
    [InlineData("aot", """{"Name":"Generated","Value":23}""", "Generated", 23)]
    [InlineData("custom", """{"name":"Custom","value":31}""", "Custom", 31)]
    public async Task should_stream_json_from_non_seekable_blob_and_dispose_download(
        string mode,
        string json,
        string expectedName,
        int expectedValue
    )
    {
        var location = new BlobLocation("bucket", $"{mode}.json");
        var stream = new TrackingNonSeekableStream(Encoding.UTF8.GetBytes(json));
        _storage.OpenReadStreamAsync(location, AbortToken).Returns(new BlobDownloadResult(stream, $"{mode}.json"));

        var result = mode switch
        {
            "aot" => await _storage.GetBlobContentAsync(location, TestDataJsonContext.Default.TestData, AbortToken),
            "custom" => await _storage.GetBlobContentAsync<TestData>(
                location,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                AbortToken
            ),
            _ => await _storage.GetBlobContentAsync<TestData>(location, cancellationToken: AbortToken),
        };

        result.Should().BeEquivalentTo(new TestData { Name = expectedName, Value = expectedValue });
        stream.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_dispose_download_when_streamed_json_is_malformed()
    {
        var location = new BlobLocation("bucket", "malformed.json");
        var stream = new TrackingNonSeekableStream("{"u8.ToArray());
        _storage.OpenReadStreamAsync(location, AbortToken).Returns(new BlobDownloadResult(stream, "malformed.json"));

        var read = () => _storage.GetBlobContentAsync<TestData>(location, cancellationToken: AbortToken).AsTask();

        await read.Should().ThrowAsync<JsonException>();
        stream.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_propagate_cancellation_and_dispose_download_while_streaming_json()
    {
        var location = new BlobLocation("bucket", "cancelled.json");
        var stream = new CancellationOnlyStream();
        using var cancellationSource = new CancellationTokenSource();
        var cancellationToken = cancellationSource.Token;
        _storage
            .OpenReadStreamAsync(location, cancellationToken)
            .Returns(new BlobDownloadResult(stream, "cancelled.json"));

        var readTask = _storage.GetBlobContentAsync<TestData>(location, cancellationToken: cancellationToken).AsTask();
        await cancellationSource.CancelAsync();

        var read = () => readTask;
        await read.Should().ThrowAsync<OperationCanceledException>();
        stream.IsDisposed.Should().BeTrue();
    }
#pragma warning restore CA2000

    #endregion
}

file sealed class TrackingNonSeekableStream(byte[] bytes) : MemoryStream(bytes)
{
    public bool IsDisposed { get; private set; }

    public override bool CanSeek => false;

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }
}

file sealed class CancellationOnlyStream : Stream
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

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }
}

/// <summary>Minimal in-memory <see cref="IBlobStorage"/> used to prove content/JSON helpers round-trip end to end.</summary>
file sealed class InMemoryBlobStorage : IBlobStorage
{
    private readonly Dictionary<string, byte[]> _store = new(StringComparer.Ordinal);

    public bool RequiresContainerProvisioning => false;

    public async ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        _store[location.ToString()] = buffer.ToArray();
    }

    public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        if (!_store.TryGetValue(location.ToString(), out var bytes))
        {
            return ValueTask.FromResult<BlobDownloadResult?>(null);
        }

#pragma warning disable CA2000 // Ownership of the stream and download result transfers to the caller through the returned value.
        var result = new BlobDownloadResult(new MemoryStream(bytes), location.Path);
#pragma warning restore CA2000

        return ValueTask.FromResult<BlobDownloadResult?>(result);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public sealed class TestData
{
    public string Name { get; set; } = "";
    public int Value { get; set; }
}

[JsonSerializable(typeof(TestData))]
internal sealed partial class TestDataJsonContext : JsonSerializerContext;
