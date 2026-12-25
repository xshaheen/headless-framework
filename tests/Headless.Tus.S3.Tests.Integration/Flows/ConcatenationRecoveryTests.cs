// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Amazon.S3.Model;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Time.Testing;
using Tests.TestSetup;
using tusdotnet.Interfaces;

namespace Tests.Flows;

/// <summary>
/// What a concatenation that stopped partway leaves in the bucket, and that a cleanup pass finds and removes it. A
/// stopped process sends nothing more, so the request gate refuses everything after the last request that went through.
/// Each test owns a key prefix, because a pass covers its whole prefix.
/// </summary>
public abstract class ConcatenationRecoveryTestsBase(IS3TestBackend backend) : TestBase
{
    private const int _MiB = 1024 * 1024;

    private readonly S3TestClient _client = backend.CreateClient();

    // wall-clock: storage stamps a multipart upload with its own time, which a pass compares with the store's clock.
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = TusS3StoreFactory.Bucket,
        Prefix = $"concat-recovery-{Guid.NewGuid():N}/",
        PartSize = 5 * _MiB,
    };

    private TusS3RawObjects _raw = null!;
    private TusS3Store _store = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
        _raw = new TusS3RawObjects(_client, _options);
        _store = _CreateStore();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _client.Gate.Disarm();
        _Restart();
        _client.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_remove_the_final_object_when_the_process_stopped_before_its_record(bool multipart)
    {
        // given - a process that stops once the final object is written, in one request or from several parts
        var (partials, _) = await _UploadPartialsAsync(multipart);
        var before = await _ListKeysAsync();
        _client.Gate.StopAfter(_IsWriteOfAFinishedObject);
        await _ConcatenateAndFailAsync(partials);

        _Restart();
        (await _ListKeysAsync()).Except(before, StringComparer.Ordinal).Should().Contain(key => !key.Contains("/."));

        // when, then - a pass leaves it alone for a day, in case the build is still running
        _clock.Advance(TimeSpan.FromHours(23));
        (await _RunPassAsync()).Should().Be((0, 0));
        (await _ListKeysAsync()).Should().NotEqual(before);

        // and then removes it without an observer hearing of an upload nobody ever knew; the partials stay
        _clock.Advance(TimeSpan.FromHours(1));
        (await _store.GetExpiredFilesAsync(AbortToken)).Should().BeEmpty();
        (await _RunPassAsync()).Should().Be((0, 0));
        (await _ListKeysAsync()).Should().Equal(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_abort_the_multipart_upload_when_the_process_stopped_during_the_build(
        bool isRecorded
    )
    {
        // given - a process that stops after its first part, or before it could record the multipart upload it created
        var (partials, _) = await _UploadPartialsAsync(multipart: true);
        var before = await _ListKeysAsync();
        var last = isRecorded ? S3Operation.UploadPartCopy : S3Operation.CreateMultipartUpload;
        _client.Gate.StopAfter(request => string.Equals(S3Operation.Of(request), last, StringComparison.Ordinal));
        await _ConcatenateAndFailAsync(partials);

        _Restart();
        (await _ListMultipartUploadsAsync()).Should().ContainSingle();

        // when
        _clock.Advance(TimeSpan.FromHours(25));
        (await _RunPassAsync()).Should().Be((0, 0));

        // then
        (await _ListMultipartUploadsAsync()).Should().BeEmpty();
        (await _ListKeysAsync()).Should().Equal(before);
    }

    [Fact]
    public virtual async Task should_keep_the_final_upload_when_the_process_stopped_before_its_state_was_deleted()
    {
        // given - a process that stops after the record, once the state says so
        var (partials, content) = await _UploadPartialsAsync(multipart: false);
        var isRecorded = false;
        _client.Gate.StopAfter(request =>
        {
            var isSeal = isRecorded && _KeyOf(request).EndsWith("/info", StringComparison.Ordinal);
            isRecorded |= _IsWriteOfARecord(request);

            return isSeal;
        });
        await _ConcatenateAndFailAsync(partials);

        _Restart();
        var finalId = await _FindFinalIdAsync(partials);
        (await _raw.ReadStateAsync(finalId, AbortToken))!.Status.Should().Be(TusS3UploadStatus.Committed);

        // when
        _clock.Advance(TimeSpan.FromHours(25));
        (await _RunPassAsync()).Should().Be((0, 0));

        // then - only the state is gone
        (await _raw.ReadStateAsync(finalId, AbortToken)).Should().BeNull();
        (await _raw.ReadFinishedObjectAsync(finalId, AbortToken)).Should().Equal(content);
        (await _store.GetUploadLengthAsync(finalId, AbortToken)).Should().Be(content.Length);
    }

    [Fact]
    public virtual async Task should_remove_a_final_upload_whose_process_stopped_right_after_its_record()
    {
        // given - a state that still says the record is being written, although it is
        var (partials, _) = await _UploadPartialsAsync(multipart: false);
        var before = await _ListKeysAsync();
        _client.Gate.StopAfter(_IsWriteOfARecord);
        await _ConcatenateAndFailAsync(partials);

        _Restart();
        var finalId = await _FindFinalIdAsync(partials);
        (await _raw.ReadCompletedRecordAsync(finalId, AbortToken)).Should().NotBeNull();

        // when
        _clock.Advance(TimeSpan.FromHours(25));
        (await _RunPassAsync()).Should().Be((0, 0));

        // then - the object and the record went together
        (await _ListKeysAsync()).Should().Equal(before);
    }

    [Fact]
    public virtual async Task should_leave_a_running_build_alone()
    {
        // given - a build held at a part copy
        var (partials, content) = await _UploadPartialsAsync(multipart: true);
        var before = await _ListKeysAsync();
        _client.Gate.Arm(static request => S3Operation.Of(request) is S3Operation.UploadPartCopy);
        var build = _store.CreateFinalFileAsync(partials, metadata: null, AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when
        _clock.Advance(TimeSpan.FromHours(23));
        var pass = await _RunPassAsync();
        _client.Gate.ReleaseOne();
        _client.Gate.ReleaseOne();
        var finalId = await build;

        // then - the final upload is whole, and nothing of its build is left beside it
        pass.Should().Be((0, 0));
        (await _raw.ReadFinishedObjectAsync(finalId, AbortToken)).Should().Equal(content);
        (await _raw.ReadCompletedRecordAsync(finalId, AbortToken))!.ExpiresAt.Should().BeNull();
        (await _ListKeysAsync())
            .Except(before, StringComparer.Ordinal)
            .Should()
            .BeEquivalentTo([_raw.Keys.FinishedObject(finalId), _raw.Keys.CompletedRecord(finalId)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_record_nothing_when_a_pass_removed_the_build_first(bool multipart)
    {
        // given - a build that outlives its day, held before its only object write or before it records its object
        var (partials, _) = await _UploadPartialsAsync(multipart);
        var before = await _ListKeysAsync();
        _client.Gate.Reset();
        _client.Gate.Arm(request =>
            multipart
                ? _client.Gate.Count(S3Operation.CompleteMultipartUpload) > 0
                    && _KeyOf(request).EndsWith("/info", StringComparison.Ordinal)
                : _IsWriteOfAFinishedObject(request)
        );
        var build = _store.CreateFinalFileAsync(partials, metadata: null, AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when
        _clock.Advance(TimeSpan.FromHours(24));
        await _RunPassAsync();
        _client.Gate.ReleaseOne();
        var act = async () => await build;

        // then
        TusS3StateStore.IsStaleWrite((await act.Should().ThrowAsync<AmazonS3Exception>()).Which).Should().BeTrue();
        (await _ListKeysAsync()).Should().Equal(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_keep_the_object_and_its_record_together_when_the_caller_cancels(bool afterRecord)
    {
        // given - a caller that gives up after the final object, or its record, landed and before it hears of it
        var (partials, _) = await _UploadPartialsAsync(multipart: false);
        var before = await _ListKeysAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _client.Gate.CancelBeforeAnswer(afterRecord ? _IsWriteOfARecord : _IsWriteOfAFinishedObject, () =>
            caller.Cancel()
        );

        // when
        var build = _store.CreateFinalFileAsync(partials, metadata: null, caller.Token);

        try
        {
            await build;
        }
        catch (OperationCanceledException)
        {
            // The caller may or may not hear of the upload; what storage holds has to agree either way.
        }

        // then
        caller.IsCancellationRequested.Should().BeTrue();
        var left = (await _ListKeysAsync()).Except(before, StringComparer.Ordinal).ToList();
        var hasObject = left.Exists(key => !key.Contains("/.", StringComparison.Ordinal));
        var hasRecord = left.Exists(key => key.Contains(TusS3Keys.CompletedFolder, StringComparison.Ordinal));
        hasObject.Should().Be(hasRecord, "left behind: {0}", string.Join(", ", left));
        left.Should().NotContain(key => key.EndsWith("/info", StringComparison.Ordinal));
    }

    [Fact]
    public virtual async Task should_stop_the_build_when_the_caller_cancels_while_parts_are_copied()
    {
        // given
        var (partials, _) = await _UploadPartialsAsync(multipart: true);
        var before = await _ListKeysAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _client.Gate.Arm(static request => S3Operation.Of(request) is S3Operation.UploadPartCopy);
        var build = _store.CreateFinalFileAsync(partials, metadata: null, caller.Token);
        await _client.Gate.WaitForArrivalAsync(AbortToken);

        // when
        await caller.CancelAsync();
        var act = async () => await build;

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _ListMultipartUploadsAsync()).Should().BeEmpty();
        (await _ListKeysAsync()).Should().Equal(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_refuse_the_id_of_a_finished_upload_and_leave_that_upload_whole(bool multipart)
    {
        // given - a finished upload, and an id provider that hands out its id again
        var (partials, content) = await _UploadPartialsAsync(multipart);
        var first = content[..(multipart ? 5 * _MiB : 300)];
        var before = await _ListKeysAsync();
        var store = _CreateStore(new FixedFileIdProvider(partials[0]));

        // when
        var act = () => store.CreateFinalFileAsync(partials, metadata: null, AbortToken);

        // then - nothing of the finished upload changed, and no pass finds anything to remove
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{partials[0]}*");
        _clock.Advance(TimeSpan.FromHours(25));
        (await _RunPassAsync()).Should().Be((0, 0));
        (await _ListMultipartUploadsAsync()).Should().BeEmpty();
        (await _ListKeysAsync()).Should().Equal(before);
        (await _raw.ReadFinishedObjectAsync(partials[0], AbortToken)).Should().Equal(first);
        (await _raw.ReadCompletedRecordAsync(partials[0], AbortToken))!.UploadLength.Should().Be(first.Length);
    }

    private TusS3Store _CreateStore(ITusFileIdProvider? fileIdProvider = null)
    {
        return new TusS3Store(
            _client.S3,
            _options,
            fileIdProvider: fileIdProvider,
            loggerFactory: LoggerFactory,
            timeProvider: _clock
        );
    }

    private async Task _ConcatenateAndFailAsync(string[] partials)
    {
        var act = () => _store.CreateFinalFileAsync(partials, metadata: null, AbortToken);
        await act.Should().ThrowAsync<AmazonS3Exception>();
    }

    /// <summary>Uploads two partials whose final upload is one object write, or one part copy each.</summary>
    private async Task<(string[] Ids, byte[] Content)> _UploadPartialsAsync(bool multipart)
    {
        int[] lengths = multipart ? [5 * _MiB, 5 * _MiB] : [300, 700];
        var ids = new string[lengths.Length];
        var content = new List<byte>();

        for (var i = 0; i < lengths.Length; i++)
        {
            var bytes = Faker.Random.Bytes(lengths[i]);
            ids[i] = await _store.CreatePartialFileAsync(bytes.Length, metadata: null, AbortToken);
            await using var body = new MemoryStream(bytes, writable: false);
            await _store.AppendDataAsync(ids[i], body, AbortToken);
            content.AddRange(bytes);
        }

        return (ids, [.. content]);
    }

    private void _Restart()
    {
        _client.Gate.FailWhen(null);
    }

    private static string _KeyOf(HttpRequestMessage request)
    {
        return request.RequestUri?.AbsolutePath ?? "";
    }

    // Every other object the store writes lies in one of its dot folders.
    private static bool _IsWriteOfAFinishedObject(HttpRequestMessage request)
    {
        return S3Operation.Of(request) is S3Operation.PutObject or S3Operation.CompleteMultipartUpload
            && !_KeyOf(request).Contains("/.", StringComparison.Ordinal);
    }

    private static bool _IsWriteOfARecord(HttpRequestMessage request)
    {
        return S3Operation.Of(request) is S3Operation.PutObject or S3Operation.CopyObject
            && _KeyOf(request).Contains(TusS3Keys.CompletedFolder, StringComparison.Ordinal);
    }

    private async Task<string> _FindFinalIdAsync(string[] partials)
    {
        var root = _raw.Keys.FinishedObjectRoot;

        return (await _ListKeysAsync())
            .Where(key => !key.Contains("/.", StringComparison.Ordinal))
            .Select(key => key[root.Length..])
            .Except(partials, StringComparer.Ordinal)
            .Should()
            .ContainSingle()
            .Subject;
    }

    private async Task<(int Removed, int Offered)> _RunPassAsync()
    {
        var offered = 0;
        var removed = await _store.RemoveExpiredUploadsAsync(
            (_, _) =>
            {
                offered++;

                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        return (removed, offered);
    }

    private async Task<List<string>> _ListKeysAsync()
    {
        var response = await _client.S3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = _options.NormalizedPrefix },
            AbortToken
        );

        return [.. (response.S3Objects ?? []).Select(static o => o.Key).Order(StringComparer.Ordinal)];
    }

    private async Task<List<MultipartUpload>> _ListMultipartUploadsAsync()
    {
        var response = await _client.S3.ListMultipartUploadsAsync(
            new ListMultipartUploadsRequest { BucketName = _options.Bucket, Prefix = _options.NormalizedPrefix },
            AbortToken
        );

        return response.MultipartUploads ?? [];
    }

    private sealed class FixedFileIdProvider(string fileId) : ITusFileIdProvider
    {
        public Task<string> CreateId(string metadata)
        {
            return Task.FromResult(fileId);
        }

        public Task<bool> ValidateId(string fileId)
        {
            return Task.FromResult(true);
        }
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsConcatenationRecoveryTests(TusS3RustFsFixture fixture)
    : ConcatenationRecoveryTestsBase(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackConcatenationRecoveryTests(TusS3LocalStackFixture fixture)
    : ConcatenationRecoveryTestsBase(fixture);
