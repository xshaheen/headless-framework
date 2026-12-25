// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Amazon.S3.Model;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Time.Testing;
using Tests.TestSetup;

namespace Tests.Flows;

/// <summary>
/// What a consumer's claim leaves behind when a process stops between two storage requests, and how it shares the
/// upload's completed record with the other writers: a completion the client repeats, a deadline change, and the
/// cleanup pass. Each test owns a key prefix, because a pass covers its whole prefix.
/// </summary>
public abstract class UploadClaimRecoveryTestsBase(IS3TestBackend backend) : TestBase
{
    private static readonly DateTimeOffset _Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _Duration = TimeSpan.FromMinutes(5);

    private readonly S3TestClient _client = backend.CreateClient();
    private readonly FakeTimeProvider _clock = new(_Start);

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = TusS3StoreFactory.Bucket,
        Prefix = $"claims-{Guid.NewGuid():N}/",
    };

    private TusS3Store _store = null!;
    private TusS3RawObjects _raw = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
        _store = new TusS3Store(_client.S3, _options, loggerFactory: LoggerFactory, timeProvider: _clock);
        _raw = new TusS3RawObjects(_client, _options);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _client.Gate.Disarm();
        _client.Gate.FailWhen(null);
        _client.Gate.LandThenRejectWhen(null);
        _client.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(7)]
    [InlineData(null)]
    public virtual async Task should_finish_a_consumers_removal_that_stopped_after_it_was_committed(int? daysAhead)
    {
        // given - a consumer whose process stops once its removal is committed, before anything is deleted
        var fileId = await _CreateFinishedAsync(daysAhead is { } days ? _Start.AddDays(days) : null);
        var token = await _ClaimAsync(fileId);
        _client.Gate.FailWhen(static request =>
            S3Operation.Of(request) is S3Operation.DeleteObject or S3Operation.DeleteObjects
        );
        var stopped = () => _store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await stopped.Should().ThrowAsync<AmazonS3Exception>();
        _client.Gate.FailWhen(null);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.RemovalClaimedAt.Should().NotBeNull();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().NotBeNull();

        // when - a pass runs six minutes later
        _clock.Advance(TimeSpan.FromMinutes(6));
        var (removed, offered) = await _RunPassAsync();

        // then - it finishes the removal, markers included, and reports no expired upload
        removed.Should().Be(0);
        offered.Should().BeEmpty();
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_finish_its_own_removal_when_the_consumer_repeats_it()
    {
        // given - a removal that was committed and then failed
        var fileId = await _CreateFinishedAsync(_Start.AddDays(7));
        var token = await _ClaimAsync(fileId);
        _client.Gate.FailWhen(static request =>
            S3Operation.Of(request) is S3Operation.DeleteObject or S3Operation.DeleteObjects
        );
        var stopped = () => _store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await stopped.Should().ThrowAsync<AmazonS3Exception>();
        _client.Gate.FailWhen(null);

        // when, then - nobody can take or keep the upload any more, and its consumer can still finish
        (await _store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeFalse();
        (await _store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeFalse();
        (await _store.TryReleaseClaimAsync(fileId, token, AbortToken)).Should().BeFalse();
        (await _store.SetRetentionDeadlineAsync(fileId, expiresAt: null, AbortToken)).Should().BeFalse();
        (await _store.TryRemoveClaimedAsync(fileId, token, AbortToken)).Should().BeTrue();
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_refuse_a_consumer_the_upload_a_pass_already_took()
    {
        // given - an overdue upload whose consumer's claim expired, and a pass that stops after it took the upload
        var fileId = await _CreateFinishedAsync(_Start.AddMinutes(1));
        var token = await _ClaimAsync(fileId);
        _clock.Advance(TimeSpan.FromMinutes(6));
        await _store.RemoveExpiredUploadsAsync(
            static (_, _) => throw new InvalidOperationException("The observer failed."),
            AbortToken
        );

        // when
        var removed = await _store.TryRemoveClaimedAsync(fileId, token, AbortToken);

        // then - the removal stays the pass's, which tells the observers again
        removed.Should().BeFalse();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().NotBeNull();
        (await _RunPassAsync()).Offered.Should().Equal(fileId);
    }

    [Fact]
    public virtual async Task should_refuse_a_claim_until_the_client_repeats_a_completion_that_stopped_half_done()
    {
        // given - an upload that finishes by declaring its length, and whose completion stopped between its record
        // and the state that seals it
        var content = Faker.Random.Bytes(1000);
        var fileId = await _store.CreateFileAsync(-1, metadata: null, AbortToken);
        await _AppendAsync(fileId, content);
        var recordKey = _raw.Keys.CompletedRecord(fileId);
        var infoKey = _raw.Keys.Info(fileId);
        var recorded = 0;
        _client.Gate.FailWhen(request =>
        {
            if (_IsWriteOf(request, recordKey))
            {
                Volatile.Write(ref recorded, 1);
            }

            return Volatile.Read(ref recorded) == 1 && _IsWriteOf(request, infoKey);
        });
        var declare = () => _store.SetUploadLengthAsync(fileId, content.Length, AbortToken);
        await declare.Should().ThrowAsync<AmazonS3Exception>();
        _client.Gate.FailWhen(null);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken)).Should().NotBeNull();
        (await _raw.ReadStateAsync(fileId, AbortToken))!.Status.Should().Be(TusS3UploadStatus.Committing);

        // when - a consumer comes before the client repeats its request, and again after
        var early = await _store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken);
        await _store.SetUploadLengthAsync(fileId, content.Length, AbortToken);
        var token = await _ClaimAsync(fileId);

        // then - the claim the repeated completion could have overwritten was refused, and the later one holds
        early.Should().BeFalse();
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ClaimToken.Should().Be(token);
        (await _store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData("consumer")]
    [InlineData("pass")]
    public virtual async Task should_leave_nothing_after_the_next_pass_when_storage_refuses_to_delete_the_object_once(
        string removedBy
    )
    {
        // given - an upload whose removal deletes everything except the finished object, which storage refuses
        var fileId = await _CreateFinishedAsync(_Start.AddMinutes(1));
        var objectKey = _raw.Keys.FinishedObject(fileId);
        _client.Gate.RefuseDeleteOnce(objectKey, async (key, cancellationToken) =>
            await _client.S3.DeleteObjectAsync(_options.Bucket, key, cancellationToken)
        );

        if (removedBy is "consumer")
        {
            var token = await _ClaimAsync(fileId);
            var refused = () => _store.TryRemoveClaimedAsync(fileId, token, AbortToken);
            await refused.Should().ThrowAsync<AmazonS3Exception>();
        }
        else
        {
            _clock.Advance(TimeSpan.FromMinutes(2));
            (await _RunPassAsync()).Removed.Should().Be(0);
        }

        (await _ListKeysAsync()).Should().Contain(objectKey);

        // when - the next pass runs
        _clock.Advance(TimeSpan.FromMinutes(6));
        await _RunPassAsync();

        // then - neither the object nor the record is left
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_leave_nothing_when_the_caller_cancels_a_removal_that_started_deleting(
        bool isObjectDeleted
    )
    {
        // given - a finished upload no pass would ever remove, whose removal is held at its first delete, or at the
        // one that follows the finished object's
        var fileId = await _CreateFinishedAsync(deadline: null);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _client.Gate.Arm(request =>
            S3Operation.Of(request) is S3Operation.DeleteObjects
            || (!isObjectDeleted && S3Operation.Of(request) is S3Operation.DeleteObject)
        );
        var removal = _store.DeleteFileAsync(fileId, caller.Token);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when - its caller goes away
        await caller.CancelAsync();
        _client.Gate.ReleaseOne();
        await removal;

        // then - no record is left that names content which is gone
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_leave_the_marker_of_a_removal_that_is_not_committed_yet()
    {
        // given - a consumer that wrote the marker of its removal, on an upload without a deadline, and is held at
        // the record
        var fileId = await _CreateFinishedAsync(deadline: null);
        var token = await _ClaimAsync(fileId);
        _client.Gate.Arm(request => _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId)));
        var removal = _store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();
        var marker = (await _ListMarkersAsync()).Should().ContainSingle().Subject;

        // when - a pass runs meanwhile
        var (removedByPass, offered) = await _RunPassAsync();

        // then - it leaves the marker and the upload alone
        removedByPass.Should().Be(0);
        offered.Should().BeEmpty();
        (await _ListMarkersAsync()).Should().Equal(marker);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().NotBeNull();

        // and the consumer's removal finishes
        _client.Gate.ReleaseOne();
        (await removal).Should().BeTrue();
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_clear_the_deadline_and_keep_the_claim_a_renewal_moved_meanwhile()
    {
        // given - a deadline change that read the record and is held at its write
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = await _ClaimAsync(fileId);
        _clock.Advance(TimeSpan.FromMinutes(1));
        _client.Gate.Arm(request => _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId)));
        var keep = _store.SetRetentionDeadlineAsync(fileId, expiresAt: null, AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when - the claim is renewed before that write goes on
        (await _store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        _client.Gate.ReleaseOne();
        var kept = await keep;

        // then - the change is made on top of the renewal
        kept.Should().BeTrue();
        var record = (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!;
        record.ExpiresAt.Should().BeNull();
        record.ClaimToken.Should().Be(token);
        record.ClaimExpiresAt.Should().Be(_Start.AddMinutes(6));
        (await _ListMarkersAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_remove_an_upload_that_changed_meanwhile_only_while_it_is_still_the_consumers(
        bool isTaken
    )
    {
        // given - a removal that read the record and is held at its write
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = await _ClaimAsync(fileId);
        _client.Gate.Arm(request => _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId)));
        var removal = _store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when - its claim expires and another consumer takes the upload, or only the deadline moves
        if (isTaken)
        {
            _clock.Advance(_Duration);
            await _ClaimAsync(fileId);
        }
        else
        {
            (await _store.SetRetentionDeadlineAsync(fileId, _Start.AddDays(2), AbortToken)).Should().BeTrue();
        }

        _client.Gate.ReleaseOne();
        var removed = await removal;

        // then - the successor's upload stays, and an upload still held leaves nothing behind
        removed.Should().Be(!isTaken);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken) is not null).Should().Be(isTaken);

        if (!isTaken)
        {
            (await _ListKeysAsync()).Should().BeEmpty();
        }
    }

    [Fact]
    public virtual async Task should_keep_the_marker_of_an_overdue_upload_a_consumer_holds()
    {
        // given
        var fileId = await _CreateFinishedAsync(_Start.AddMinutes(1));
        await _ClaimAsync(fileId);
        _clock.Advance(TimeSpan.FromMinutes(2));

        // when
        var (removed, offered) = await _RunPassAsync();

        // then
        removed.Should().Be(0);
        offered.Should().BeEmpty();
        (await _ListMarkersAsync()).Should().Equal(_raw.Keys.ExpiringMarker(fileId, _Start.AddMinutes(1)));
    }

    [Fact]
    public virtual async Task should_report_a_release_that_landed_although_its_answer_was_lost()
    {
        // given
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = await _ClaimAsync(fileId);
        var rejected = 0;
        _client.Gate.LandThenRejectWhen(request =>
            _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId)) && Interlocked.Increment(ref rejected) == 1
        );

        // when
        var released = await _store.TryReleaseClaimAsync(fileId, token, AbortToken);

        // then - the caller is not told it lost the upload
        released.Should().BeTrue();
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ClaimToken.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_not_take_another_consumers_release_for_its_own()
    {
        // given - a release that read the record and is held at its write
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = await _ClaimAsync(fileId);
        _client.Gate.Arm(request => _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId)));
        var release = _store.TryReleaseClaimAsync(fileId, token, AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when - its claim expires, and another consumer takes the upload and gives it back
        _clock.Advance(_Duration);
        var successor = await _ClaimAsync(fileId);
        (await _store.TryReleaseClaimAsync(fileId, successor, AbortToken)).Should().BeTrue();
        _client.Gate.ReleaseOne();

        // then
        (await release).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_list_nothing_when_a_consumer_removes_its_upload()
    {
        // given
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = await _ClaimAsync(fileId);
        _client.Gate.Reset();

        // when
        var removed = await _store.TryRemoveClaimedAsync(fileId, token, AbortToken);

        // then - one read, the nearer marker and the record, and the deletes of the object, the record, and both markers
        removed.Should().BeTrue();
        _client.Gate.Count(S3Operation.GetObject).Should().Be(1);
        _client.Gate.Count(S3Operation.PutObject).Should().Be(2);
        _client.Gate.Count(S3Operation.DeleteObjects).Should().Be(1);
        _client.Gate.Count(S3Operation.DeleteObject).Should().Be(3);
        _client.Gate.TotalRequests.Should().Be(7);
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_cost_one_read_and_one_write_for_a_renewal_or_release_and_one_read_more_for_a_claim()
    {
        // given
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = Guid.NewGuid();

        // when, then
        await _ShouldCostAsync(() => _store.TryClaimAsync(fileId, token, _Duration, AbortToken), reads: 2);
        await _ShouldCostAsync(() => _store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken), reads: 1);
        await _ShouldCostAsync(() => _store.TryReleaseClaimAsync(fileId, token, AbortToken), reads: 1);
    }

    private async Task _ShouldCostAsync(Func<Task<bool>> change, int reads)
    {
        _client.Gate.Reset();
        (await change()).Should().BeTrue();
        _client.Gate.Count(S3Operation.GetObject).Should().Be(reads);
        _client.Gate.Count(S3Operation.PutObject).Should().Be(1);
        _client.Gate.TotalRequests.Should().Be(reads + 1);
    }

    private static bool _IsWriteOf(HttpRequestMessage request, string key)
    {
        return S3Operation.Of(request) is S3Operation.PutObject or S3Operation.CopyObject
            && (request.RequestUri?.AbsolutePath ?? "").EndsWith(key, StringComparison.Ordinal);
    }

    private async Task<string> _CreateFinishedAsync(DateTimeOffset? deadline)
    {
        var fileId = await _store.CreateFileAsync(300, metadata: null, AbortToken);
        await _AppendAsync(fileId, Faker.Random.Bytes(300));

        if (deadline is not null)
        {
            (await _store.SetRetentionDeadlineAsync(fileId, deadline, AbortToken)).Should().BeTrue();
        }

        return fileId;
    }

    private async Task _AppendAsync(string fileId, byte[] content)
    {
        await using var stream = new MemoryStream(content);
        await _store.AppendDataAsync(fileId, stream, AbortToken);
    }

    private async Task<Guid> _ClaimAsync(string fileId)
    {
        var token = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();

        return token;
    }

    private async Task<(int Removed, List<string> Offered)> _RunPassAsync()
    {
        var offered = new List<string>();
        var removed = await _store.RemoveExpiredUploadsAsync(
            (upload, _) =>
            {
                offered.Add(upload.FileId);

                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        return (removed, offered);
    }

    private Task<List<string>> _ListMarkersAsync()
    {
        return _ListKeysAsync(_raw.Keys.ExpiringRoot);
    }

    private async Task<List<string>> _ListKeysAsync(string? prefix = null)
    {
        var response = await _client.S3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = prefix ?? _options.NormalizedPrefix },
            AbortToken
        );

        return [.. (response.S3Objects ?? []).Select(o => o.Key)];
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsUploadClaimRecoveryTests(TusS3RustFsFixture fixture) : UploadClaimRecoveryTestsBase(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackUploadClaimRecoveryTests(TusS3LocalStackFixture fixture)
    : UploadClaimRecoveryTestsBase(fixture);
