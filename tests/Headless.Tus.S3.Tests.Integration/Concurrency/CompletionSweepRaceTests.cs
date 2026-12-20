// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Time.Testing;
using Tests.TestSetup;

namespace Tests.Concurrency;

/// <summary>
/// A final PATCH still finishing an upload while the expiry sweep finds that upload expired. The sweep holds no tus
/// lock, so the request gate holds the completion at one storage call while the sweep runs. Whichever side wins, the
/// upload must end either completed with its finished object readable, or gone with no completed record: never a
/// record that tells clients the upload finished while its object is deleted.
/// </summary>
public abstract class CompletionSweepRaceTestsBase(IS3TestBackend backend) : TestBase
{
    private const int _MiB = 1024 * 1024;

    private readonly S3TestClient _client = backend.CreateClient();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = TusS3StoreFactory.Bucket,
        Prefix = $"race-{Guid.NewGuid():N}/",
        PartSize = 5 * _MiB,
    };

    private TusS3Store _store = null!;
    private TusS3RawObjects _raw = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
        // No HTTP context accessor: the sweep and the append each read the state themselves, as on two hosts.
        _store = new TusS3Store(_client.S3, _options, loggerFactory: LoggerFactory, timeProvider: _clock);
        _raw = new TusS3RawObjects(_client, _options);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _client.Gate.Disarm();
        _client.Gate.FailWhen(null);
        _client.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public virtual async Task should_skip_an_upload_whose_completion_is_writing_its_record()
    {
        // given - a multipart upload whose final PATCH has completed the multipart upload and is held at the record
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        _client.Gate.Arm(request => _IsRecordWrite(request, recordKey));
        var completion = _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        await _client.Gate.WaitForArrivalAsync(AbortToken);

        // when - the sweep runs once the expiry the upload had before completing has passed
        _clock.Advance(TimeSpan.FromMinutes(30));
        var removed = await _store.RemoveExpiredFilesAsync(AbortToken);
        _client.Gate.Disarm();
        _client.Gate.ReleaseOne();
        var (_, error) = await completion;

        // then - the sweep left the upload to its completion, which finished it
        removed.Should().Be(0);
        error.Should().BeNull();
        await _AssertNoRecordWithoutObjectAsync(fileId);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().BeNull();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_record_nothing_when_the_sweep_claimed_the_upload_first()
    {
        // given - an upload below one part whose final PATCH is held at the write of its finished object
        var content = Faker.Random.Bytes(1000);
        var fileId = await _CreateExpiringUploadAsync(content, 300);
        _client.Gate.Arm(S3Operation.PutObject, _raw.Keys.FinishedObject(fileId));
        var completion = _Settle(_AppendAsync(fileId, content[300..]));
        await _client.Gate.WaitForArrivalAsync(AbortToken);

        // when - the sweep claims and removes the expired completing upload, then the completion goes on
        _clock.Advance(TimeSpan.FromMinutes(30));
        var removed = await _store.RemoveExpiredFilesAsync(AbortToken);
        _client.Gate.Disarm();
        _client.Gate.ReleaseOne();
        var (_, error) = await completion;

        // then - the completion fails with the untranslated stale write, which tusdotnet answers with a 500, and
        // records nothing, so no client is told the upload finished, and deletes the finished object its write
        // created after the sweep had already deleted that key
        removed.Should().Be(1);
        var staleWrite = error.Should().BeOfType<AmazonS3Exception>().Subject;
        TusS3StateStore.IsStaleWrite(staleWrite).Should().BeTrue();
        await _AssertNoRecordWithoutObjectAsync(fileId);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
        (await _store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_keep_the_finished_object_when_a_committing_completion_won()
    {
        // given - an upload below one part whose first final PATCH is held at the write of its finished object
        var content = Faker.Random.Bytes(1000);
        var fileId = await _CreateExpiringUploadAsync(content, 300);
        _client.Gate.Arm(S3Operation.PutObject, _raw.Keys.FinishedObject(fileId));
        var loser = _Settle(_AppendAsync(fileId, content[300..]));
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // and a re-sent final PATCH that writes the finished object, marks the upload committing, then fails its record
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        _client.Gate.FailWhen(request => _IsRecordWrite(request, recordKey));
        var (_, recordError) = await _Settle(_AppendAsync(fileId, content[300..]));
        recordError.Should().BeAssignableTo<AmazonS3Exception>();
        _client.Gate.FailWhen(null);

        // when - the first completion goes on and loses its committing write
        _client.Gate.ReleaseOne();
        var (_, error) = await loser;

        // then - it fails as stale but leaves the committing upload's finished object in place
        TusS3StateStore.IsStaleWrite(error.Should().BeOfType<AmazonS3Exception>().Subject).Should().BeTrue();
        (await _raw.ReadStateAsync(fileId, AbortToken))!.Status.Should().Be(TusS3UploadStatus.Committing);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);

        // and the client's next final PATCH records it
        (await _AppendAsync(fileId, content[300..])).Should().Be(700);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.UploadLength.Should().Be(content.Length);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
    }

    [Fact]
    public virtual async Task should_keep_the_finished_object_when_another_completion_recorded_it()
    {
        // given - an upload below one part whose first final PATCH is held at the write of its finished object
        var content = Faker.Random.Bytes(1000);
        var fileId = await _CreateExpiringUploadAsync(content, 300);
        _client.Gate.Arm(S3Operation.PutObject, _raw.Keys.FinishedObject(fileId));
        var loser = _Settle(_AppendAsync(fileId, content[300..]));
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // and a re-sent final PATCH that finishes and records the upload
        (await _AppendAsync(fileId, content[300..])).Should().Be(700);

        // when - the first completion goes on and finds the state it read deleted
        _client.Gate.ReleaseOne();
        var (_, error) = await loser;

        // then - it fails as stale but leaves the completed upload's finished object and record in place
        TusS3StateStore.IsStaleWrite(error.Should().BeOfType<AmazonS3Exception>().Subject).Should().BeTrue();
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.UploadLength.Should().Be(content.Length);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_finish_a_committing_upload_on_the_resent_final_patch_within_the_grace()
    {
        // given - a final PATCH that wrote the finished object, moved the state on, and then failed its record write
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        _client.Gate.FailWhen(request => _IsRecordWrite(request, recordKey));

        var (_, recordError) = await _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        recordError.Should().BeAssignableTo<AmazonS3Exception>();
        _client.Gate.FailWhen(null);

        // then - it still reads as completing: the client is sent back to the start of its final PATCH
        (await _raw.ReadStateAsync(fileId, AbortToken))!.Status.Should().Be(TusS3UploadStatus.Committing);
        (await _store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(3 * _MiB);
        (await _store.GetExpirationAsync(fileId, AbortToken)).Should().BeNull();

        // and a sweep past its expiry, but inside the grace period, leaves it alone
        _clock.Advance(TimeSpan.FromMinutes(30));
        (await _store.RemoveExpiredFilesAsync(AbortToken)).Should().Be(0);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);

        // when - the client re-sends the final PATCH
        var appended = await _AppendAsync(fileId, content[(3 * _MiB)..]);

        // then - the upload completes with the original bytes
        appended.Should().Be(4 * _MiB);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.UploadLength.Should().Be(content.Length);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ListSegmentKeysAsync(fileId, AbortToken)).Should().BeEmpty();
    }

    // An upload holding its first bytes, set to expire ten minutes from now on the test clock.
    [Fact]
    public virtual async Task should_remove_a_committing_upload_once_past_its_expiry_and_the_grace()
    {
        // given - a final PATCH that wrote the finished object, moved the state on, and then failed its record write,
        // from a client that never re-sends it
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        _client.Gate.FailWhen(request => _IsRecordWrite(request, recordKey));

        var (_, recordError) = await _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        recordError.Should().BeAssignableTo<AmazonS3Exception>();
        _client.Gate.FailWhen(null);

        // when - the sweep runs past the expiry but inside the grace period, then past both
        _clock.Advance(TimeSpan.FromMinutes(30));
        var removedWithinGrace = await _store.RemoveExpiredFilesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(31));
        var removedPastGrace = await _store.RemoveExpiredFilesAsync(AbortToken);

        // then - only the second pass removes the upload, with its finished object
        removedWithinGrace.Should().Be(0);
        removedPastGrace.Should().Be(1);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ListSegmentKeysAsync(fileId, AbortToken)).Should().BeEmpty();
        (await _store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_finish_a_committing_upload_on_the_resent_final_patch_after_the_multipart_lifetime()
    {
        // given - a provider that aborts incomplete multipart uploads after an hour, and a final PATCH that completed
        // the multipart upload into the finished object, moved the state on, and then failed its record write
        var store = new TusS3Store(
            _client.S3,
            new TusS3StoreOptions
            {
                Bucket = _options.Bucket,
                Prefix = _options.Prefix,
                PartSize = _options.PartSize,
                Provider = _options.Provider,
                MultipartUploadLifetime = TimeSpan.FromHours(1),
            },
            loggerFactory: LoggerFactory,
            timeProvider: _clock
        );
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await store.CreateFileAsync(content.Length, metadata: null, AbortToken);
        (await _AppendAsync(fileId, content[..(3 * _MiB)], store)).Should().Be(3 * _MiB);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        _client.Gate.FailWhen(request => _IsRecordWrite(request, recordKey));

        var (_, recordError) = await _Settle(_AppendAsync(fileId, content[(3 * _MiB)..], store));
        recordError.Should().BeAssignableTo<AmazonS3Exception>();
        _client.Gate.FailWhen(null);
        var committing = await _raw.ReadStateAsync(fileId, AbortToken);
        committing!.Status.Should().Be(TusS3UploadStatus.Committing);
        committing.MultipartUploadId.Should().NotBeNull();

        // when - the client comes back once the provider's abort window has passed
        _clock.Advance(TimeSpan.FromHours(2));

        // then - the upload still exists, because its parts already became the finished object
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();

        // and the re-sent final PATCH records it with the original bytes
        (await _AppendAsync(fileId, content[(3 * _MiB)..], store)).Should().Be(4 * _MiB);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.UploadLength.Should().Be(content.Length);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_record_nothing_when_the_sweep_reclaims_a_committing_upload_stalled_past_grace()
    {
        // given - a final PATCH that wrote the finished object, marked the upload committing, and stalled at record
        // publication
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        _client.Gate.Arm(request => _IsRecordWrite(request, recordKey));
        var completion = _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        await _client.Gate.WaitForArrivalAsync(AbortToken);

        // when - the clock passes both the upload's expiry and the abandoned-commit grace, the sweep reclaims the
        // upload and deletes its finished object, and only then does the stalled completion resume
        _clock.Advance(TimeSpan.FromHours(2));
        var removed = await _store.RemoveExpiredFilesAsync(AbortToken);
        _client.Gate.Disarm();
        _client.Gate.ReleaseOne();
        var (_, error) = await completion;

        // then - the completion fails as a stale write and leaves no completed record pointing at a deleted object
        removed.Should().Be(1);
        var staleWrite = error.Should().BeOfType<AmazonS3Exception>().Subject;
        TusS3StateStore.IsStaleWrite(staleWrite).Should().BeTrue();
        await _AssertNoRecordWithoutObjectAsync(fileId);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
        (await _store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_fail_as_stale_when_the_sweep_reclaims_between_record_publication_and_state_removal()
    {
        // given - a final PATCH that wrote the finished object, marked the upload committing, published its record,
        // and stalled before completing its state transition/removal
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        var infoKey = _raw.Keys.Info(fileId);
        var recordPublished = false;
        _client.Gate.Arm(request =>
        {
            if (_IsRecordWrite(request, recordKey))
            {
                recordPublished = true;

                return false;
            }

            if (!recordPublished)
            {
                return false;
            }

            var operation = S3Operation.Of(request);

            return operation is S3Operation.PutObject or S3Operation.DeleteObject
                && (request.RequestUri?.AbsolutePath ?? "").EndsWith(infoKey, StringComparison.Ordinal);
        });
        var completion = _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when - the sweep runs past expiry and grace while the state is still Committing, deletes the finished
        // object, record, and state, and then the stalled completion resumes
        _clock.Advance(TimeSpan.FromHours(2));
        var removed = await _store.RemoveExpiredFilesAsync(AbortToken);
        _client.Gate.ReleaseOne();
        var (_, error) = await completion;

        // then - the completion fails as stale instead of reporting success for a deleted upload
        removed.Should().Be(1);
        var staleWrite = error.Should().BeOfType<AmazonS3Exception>().Subject;
        TusS3StateStore.IsStaleWrite(staleWrite).Should().BeTrue();
        await _AssertNoRecordWithoutObjectAsync(fileId);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
        (await _store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_finish_a_committed_upload_on_the_resent_final_patch_before_sweep()
    {
        // given - a final PATCH that published the record and committed the state, then failed deleting the state
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var infoKey = _raw.Keys.Info(fileId);
        _client.Gate.FailWhen(request =>
            string.Equals(S3Operation.Of(request), S3Operation.DeleteObject, StringComparison.Ordinal)
            && (request.RequestUri?.AbsolutePath ?? "").EndsWith(infoKey, StringComparison.Ordinal)
        );

        var (_, deleteError) = await _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        deleteError.Should().BeAssignableTo<AmazonS3Exception>();
        _client.Gate.FailWhen(null);

        // when - the client re-sends its final PATCH before any sweep runs
        (await _AppendAsync(fileId, content[(3 * _MiB)..])).Should().Be(4 * _MiB);

        // then - the re-sent final PATCH finishes by removing the state object
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.UploadLength.Should().Be(content.Length);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().BeNull();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_clean_up_a_committed_info_object_in_sweep_and_keep_the_upload_readable()
    {
        // given - a final PATCH that published the record and committed the state, then failed deleting the state
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var infoKey = _raw.Keys.Info(fileId);
        _client.Gate.FailWhen(request =>
            string.Equals(S3Operation.Of(request), S3Operation.DeleteObject, StringComparison.Ordinal)
            && (request.RequestUri?.AbsolutePath ?? "").EndsWith(infoKey, StringComparison.Ordinal)
        );

        var (_, deleteError) = await _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        deleteError.Should().BeAssignableTo<AmazonS3Exception>();
        _client.Gate.FailWhen(null);

        // then - before the sweep runs, GetFileAsync already treats the committed upload as readable
        (await _ReadFileContentAsync(fileId)).Should().Equal(content);

        // when - the sweep runs past both expiry and the abandoned-commit grace
        _clock.Advance(TimeSpan.FromHours(2));
        var removed = await _store.RemoveExpiredFilesAsync(AbortToken);

        // then - the sweep deletes only the leftover working set and leaves a readable completed upload
        removed.Should().Be(0);
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ListSegmentKeysAsync(fileId, AbortToken)).Should().BeEmpty();
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.UploadLength.Should().Be(content.Length);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().BeNull();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
        (await _store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(content.Length);
        (await _ReadFileContentAsync(fileId)).Should().Equal(content);
    }

    [Fact]
    public virtual async Task should_keep_the_completed_record_when_another_completion_commits_first()
    {
        // given - a final PATCH paused after publishing the completed record, before marking the state committed
        var content = Faker.Random.Bytes(7 * _MiB);
        var fileId = await _CreateExpiringUploadAsync(content, 3 * _MiB);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        var infoKey = _raw.Keys.Info(fileId);
        var recordPublished = false;
        _client.Gate.Arm(request =>
        {
            if (_IsRecordWrite(request, recordKey))
            {
                recordPublished = true;

                return false;
            }

            var operation = S3Operation.Of(request);

            return recordPublished
                && operation is S3Operation.PutObject or S3Operation.DeleteObject
                && (request.RequestUri?.AbsolutePath ?? "").EndsWith(infoKey, StringComparison.Ordinal);
        });
        var loser = _Settle(_AppendAsync(fileId, content[(3 * _MiB)..]));
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // and a re-sent final PATCH that finishes the upload first
        (await _AppendAsync(fileId, content[(3 * _MiB)..])).Should().Be(4 * _MiB);

        // when - the paused completion resumes and loses its commit write
        _client.Gate.ReleaseOne();
        var (_, error) = await loser;

        // then - it fails as stale and leaves the winner's completed record and finished object intact
        TusS3StateStore.IsStaleWrite(error.Should().BeOfType<AmazonS3Exception>().Subject).Should().BeTrue();
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.UploadLength.Should().Be(content.Length);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
    }

    private static bool _IsRecordWrite(HttpRequestMessage request, string recordKey)
    {
        var operation = S3Operation.Of(request);

        return operation is S3Operation.PutObject or S3Operation.CopyObject
            && (request.RequestUri?.AbsolutePath ?? "").EndsWith(recordKey, StringComparison.Ordinal);
    }

    private async Task<string> _CreateExpiringUploadAsync(byte[] content, int stored)
    {
        var fileId = await _store.CreateFileAsync(content.Length, metadata: null, AbortToken);
        (await _AppendAsync(fileId, content[..stored])).Should().Be(stored);
        await _store.SetExpirationAsync(fileId, _clock.GetUtcNow().AddMinutes(10), AbortToken);

        return fileId;
    }

    private async Task _AssertNoRecordWithoutObjectAsync(string fileId)
    {
        if (await _raw.ReadCompletedRecordAsync(fileId, AbortToken) is { } record)
        {
            var finished = await _raw.ReadFinishedObjectAsync(fileId, AbortToken);
            finished.Should().NotBeNull("a completed record must point at its finished object");
            finished!.LongLength.Should().Be(record.UploadLength);
        }
    }

    private async Task<byte[]> _ReadFileContentAsync(string fileId)
    {
        var file = await _store.GetFileAsync(fileId, AbortToken);
        file.Should().NotBeNull();
        await using var stream = await file!.GetContentAsync(AbortToken);
        await using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, AbortToken);

        return buffer.ToArray();
    }

    private async Task<long> _AppendAsync(string fileId, byte[] body, TusS3Store? store = null)
    {
        // Leave the test's thread first, so the append reaches the gate before the test waits for it.
        await Task.Yield();
        await using var stream = new MemoryStream(body, writable: false);

        return await (store ?? _store).AppendDataAsync(fileId, stream, AbortToken);
    }

    private static async Task<(long? Appended, Exception? Error)> _Settle(Task<long> append)
    {
        try
        {
            return (await append, null);
        }
#pragma warning disable CA1031 // The test inspects whether the completion failed and how.
        catch (Exception e)
#pragma warning restore CA1031
        {
            return (null, e);
        }
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsCompletionSweepRaceTests(TusS3RustFsFixture fixture) : CompletionSweepRaceTestsBase(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackCompletionSweepRaceTests(TusS3LocalStackFixture fixture)
    : CompletionSweepRaceTestsBase(fixture);
