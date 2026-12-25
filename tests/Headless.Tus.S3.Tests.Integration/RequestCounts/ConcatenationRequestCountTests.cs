// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Tests.TestSetup;

namespace Tests.RequestCounts;

/// <summary>
/// Pins what a concatenation costs, the state object that lets a cleanup pass find an interrupted one included.
/// </summary>
public abstract class ConcatenationRequestCountTestsBase(IS3TestBackend backend) : TestBase
{
    private const int _MiB = 1024 * 1024;

    private readonly S3TestClient _client = backend.CreateClient();

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = TusS3StoreFactory.Bucket,
        Prefix = $"concat-counts-{Guid.NewGuid():N}/",
        PartSize = 5 * _MiB,
    };

    private TusS3Store _store = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
        _store = new TusS3Store(_client.S3, _options, loggerFactory: LoggerFactory);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _client.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public virtual async Task should_join_two_small_partials_in_thirteen_requests()
    {
        // given
        string[] partials = [await _UploadPartialAsync(300), await _UploadPartialAsync(700)];
        _client.Gate.Reset();

        // when
        await _store.CreateFinalFileAsync(partials, metadata: null, AbortToken);

        // then - a missing state, a record, and the bytes of each partial; the check that the new id is free; the state,
        // the object, the committing state, the record, the committed state, and the delete of the state
        _client.Gate.TotalRequests.Should().Be(13, "counts: {0}", _Describe());
        _client.Gate.Count(S3Operation.GetObject).Should().Be(7);
        _client.Gate.Count(S3Operation.PutObject).Should().Be(4);
        _client.Gate.Count(S3Operation.CopyObject).Should().Be(1);
        _client.Gate.Count(S3Operation.DeleteObject).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_join_two_partials_of_one_part_each_in_fifteen_requests()
    {
        // given
        string[] partials = [await _UploadPartialAsync(5 * _MiB), await _UploadPartialAsync(5 * _MiB)];
        _client.Gate.Reset();

        // when
        await _store.CreateFinalFileAsync(partials, metadata: null, AbortToken);

        // then - as above, with the multipart upload, the state that records it, and two part copies in place of the
        // reads and the one object write
        _client.Gate.TotalRequests.Should().Be(15, "counts: {0}", _Describe());
        _client.Gate.Count(S3Operation.GetObject).Should().Be(5);
        _client.Gate.Count(S3Operation.CreateMultipartUpload).Should().Be(1);
        _client.Gate.Count(S3Operation.UploadPartCopy).Should().Be(2);
        _client.Gate.Count(S3Operation.CompleteMultipartUpload).Should().Be(1);
        _client.Gate.Count(S3Operation.PutObject).Should().Be(4);
        _client.Gate.Count(S3Operation.CopyObject).Should().Be(1);
        _client.Gate.Count(S3Operation.DeleteObject).Should().Be(1);
    }

    private async Task<string> _UploadPartialAsync(int length)
    {
        var fileId = await _store.CreatePartialFileAsync(length, metadata: null, AbortToken);
        await using var body = new MemoryStream(Faker.Random.Bytes(length));
        await _store.AppendDataAsync(fileId, body, AbortToken);

        return fileId;
    }

    private string _Describe()
    {
        return string.Join(", ", _client.Gate.Counts.Select(pair => $"{pair.Key}={pair.Value}"));
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsConcatenationRequestCountTests(TusS3RustFsFixture fixture)
    : ConcatenationRequestCountTestsBase(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackConcatenationRequestCountTests(TusS3LocalStackFixture fixture)
    : ConcatenationRequestCountTestsBase(fixture);
