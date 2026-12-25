// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tests.TestSetup;
using tusdotnet.Interfaces;

namespace Tests.Flows;

/// <summary>
/// The expiry sweep removes abandoned uploads with all their objects and nothing else: not a live upload, not one a
/// request changed after the sweep read it, not a completed upload, and not another writer's multipart upload. Each
/// test owns a key prefix, because a sweep covers its whole prefix.
/// </summary>
public abstract class ExpirationSweepTestsBase(IS3TestBackend backend) : TestBase
{
    private const int _MiB = 1024 * 1024;

    private static readonly DateTimeOffset _FarPast = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _FarFuture = new(3000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly S3TestClient _client = backend.CreateClient();

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = TusS3StoreFactory.Bucket,
        Prefix = $"sweep-{Guid.NewGuid():N}/",
        PartSize = 5 * _MiB,
    };

    private TusS3RawObjects _raw = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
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
    public virtual async Task should_remove_only_the_expired_upload_and_never_read_a_completed_one()
    {
        // given - an expired upload holding a part and a tail segment, a live upload, and a completed upload
        var clock = new FakeTimeProvider();
        var store = _CreateStore(clock);
        var expired = await _CreateIncompleteAsync(store, 20 * _MiB, Faker.Random.Bytes(6 * _MiB));
        await store.SetExpirationAsync(expired, clock.GetUtcNow().AddMinutes(10), AbortToken);
        var expiredUploadId = (await _raw.ReadStateAsync(expired, AbortToken))!.MultipartUploadId;
        expiredUploadId.Should().NotBeNull();

        var live = await _CreateIncompleteAsync(store, 1000, Faker.Random.Bytes(300));
        await store.SetExpirationAsync(live, clock.GetUtcNow().AddHours(2), AbortToken);

        var completedContent = Faker.Random.Bytes(400);
        var completed = await _CreateIncompleteAsync(store, completedContent.Length, completedContent);
        clock.Advance(TimeSpan.FromMinutes(30));
        _client.Gate.Reset();

        // when
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then - the sweep read only the two in-progress states, never the completed upload's record or object
        var reads = _client.Gate.Count(S3Operation.GetObject);
        var heads = _client.Gate.Count(S3Operation.HeadObject);
        reads.Should().Be(2);
        heads.Should().Be(0);

        // and only the expired upload is gone, with every object it owned
        removed.Should().Be(1);
        (await _ListKeysAsync(_raw.Keys.WorkingSet(expired))).Should().BeEmpty();
        (await _ListMultipartUploadIdsAsync(_raw.Keys.FinishedObject(expired))).Should().BeEmpty();
        (await _raw.ReadFinishedObjectAsync(expired, AbortToken)).Should().BeNull();

        (await store.GetUploadOffsetAsync(live, AbortToken)).Should().Be(300);
        (await _raw.ReadFinishedObjectAsync(completed, AbortToken)).Should().Equal(completedContent);
    }

    [Fact]
    public virtual async Task should_keep_an_upload_a_patch_commits_to_after_the_sweep_read_it()
    {
        // given - an upload with a learned sliding window, and a sweep whose clock is past its expiry
        using var host = await TusS3TestHost.StartAsync(
            _client,
            _options,
            LoggerFactory,
            timeProvider: null,
            AbortToken
        );
        var location = await host.CreateUploadAsync(20 * _MiB, metadata: null, AbortToken);
        var fileId = TusS3TestHost.FileIdOf(location);
        await _PatchAsync(host, location, Faker.Random.Bytes(1000), offset: 0);
        var before = (await _raw.ReadStateAsync(fileId, AbortToken))!;

        var sweeper = _CreateStore(new FakeTimeProvider(_FarFuture));
        _client.Gate.Arm(S3Operation.PutObject, $"{fileId}/info");

        // when - the sweep reads the upload as expired and is held before its claim; a PATCH commits meanwhile
        var sweep = sweeper.RemoveExpiredFilesAsync(AbortToken);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();
        await _PatchAsync(host, location, Faker.Random.Bytes(1000), offset: 1000);
        _client.Gate.ReleaseOne();
        var removed = await sweep;

        // then - the claim was conditional on the state the sweep read, so it failed and the upload survives intact
        removed.Should().Be(0);
        var after = (await _raw.ReadStateAsync(fileId, AbortToken))!;
        after.Status.Should().Be(TusS3UploadStatus.Active);
        after.Offset.Should().Be(2000);
        after.ExpiresAt.Should().BeAfter(before.ExpiresAt!.Value);
        (await _ListKeysAsync(_raw.Keys.Segments(fileId))).Should().HaveCount(after.Segments.Count);

        using var head = await host.HeadAsync(location, AbortToken);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Headers.GetValues("Upload-Offset").Should().ContainSingle().Which.Should().Be("2000");
    }

    [Fact]
    public virtual async Task should_remove_a_gone_upload_whatever_its_expiry()
    {
        // given - an upload the provider lost the parts of, with an expiry still far ahead
        var store = _CreateStore(timeProvider: null);
        var gone = await _CreateIncompleteAsync(store, 1000, Faker.Random.Bytes(300));
        await store.SetExpirationAsync(gone, _FarFuture, AbortToken);
        await _raw.RewriteStateAsync(gone, state => state.Status = TusS3UploadStatus.Gone, AbortToken);

        // when
        var listed = (await store.GetExpiredFilesAsync(AbortToken)).ToList();
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then
        listed.Should().Equal(gone);
        removed.Should().Be(1);
        (await _ListKeysAsync(_raw.Keys.WorkingSet(gone))).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_leave_a_completing_upload_until_its_pre_completion_expiry_passes()
    {
        // given - two completing uploads, one whose expiry from before completing is still ahead and one whose
        // expiry has passed and whose multipart upload already produced the finished object
        var clock = new FakeTimeProvider();
        var store = _CreateStore(clock);
        var fresh = await _CreateIncompleteAsync(store, 1000, Faker.Random.Bytes(300));
        await _MarkCompletingAsync(fresh, clock.GetUtcNow().AddHours(1));

        var stale = await _CreateIncompleteAsync(store, 1000, Faker.Random.Bytes(300));
        await _MarkCompletingAsync(stale, clock.GetUtcNow().AddMinutes(-1));
        await _PutAsync(_raw.Keys.FinishedObject(stale), Faker.Random.Bytes(1000));

        // when
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then - the stale one is destroyed as abandoned, never finished
        removed.Should().Be(1);
        (await _ListKeysAsync(_raw.Keys.WorkingSet(stale))).Should().BeEmpty();
        (await _raw.ReadFinishedObjectAsync(stale, AbortToken)).Should().BeNull();
        (await _raw.ReadCompletedRecordAsync(stale, AbortToken)).Should().BeNull();

        // and the fresh one is untouched, left for the client's re-sent final PATCH
        var freshState = (await _raw.ReadStateAsync(fresh, AbortToken))!;
        freshState.Status.Should().Be(TusS3UploadStatus.Completing);
        (await _ListKeysAsync(_raw.Keys.Segments(fresh))).Should().HaveCount(freshState.Segments.Count);
    }

    public virtual async Task should_abort_only_an_old_multipart_upload_its_upload_does_not_record()
    {
        // given - a tracked upload with a recorded multipart upload, an unrecorded one on the same key, and another
        // writer's multipart upload under the same prefix
        var store = _CreateStore(timeProvider: null);
        var tracked = await _CreateIncompleteAsync(store, 20 * _MiB, Faker.Random.Bytes(6 * _MiB));
        await store.SetExpirationAsync(tracked, _FarFuture, AbortToken);
        var recorded = (await _raw.ReadStateAsync(tracked, AbortToken))!.MultipartUploadId!;
        var leaked = await _InitiateMultipartUploadAsync(_raw.Keys.FinishedObject(tracked));
        var foreignKey = _options.NormalizedPrefix + "another-writer-object";
        var foreign = await _InitiateMultipartUploadAsync(foreignKey);

        // and a sweep whose clock starts at the server's own stamp on the leak, which is what the grace is counted from
        var clock = new FakeTimeProvider(await _ReadInitiatedAsync(_raw.Keys.FinishedObject(tracked), leaked));
        var sweeper = _CreateStore(clock);

        // when - a sweep while the leak is younger than the grace period
        clock.Advance(TimeSpan.FromMinutes(30));
        (await sweeper.RemoveExpiredFilesAsync(AbortToken)).Should().Be(0);

        // then - it is left alone
        (await _ListMultipartUploadIdsAsync(_raw.Keys.FinishedObject(tracked)))
            .Should()
            .BeEquivalentTo([recorded, leaked]);

        // when - a sweep once it is older
        clock.Advance(TimeSpan.FromHours(1));
        (await sweeper.RemoveExpiredFilesAsync(AbortToken)).Should().Be(0);

        // then - only the unrecorded one on the tracked key is aborted
        (await _ListMultipartUploadIdsAsync(_raw.Keys.FinishedObject(tracked))).Should().Equal(recorded);
        (await _ListMultipartUploadIdsAsync(foreignKey)).Should().Equal(foreign);
    }

    [Fact]
    public virtual async Task should_remove_a_working_set_folder_whose_state_object_is_gone()
    {
        // given - tail segments left behind with no state object
        var store = _CreateStore(timeProvider: null);
        var fileId = Guid.NewGuid().ToString("N");
        await _PutAsync(_raw.Keys.Segments(fileId) + "leftover", Faker.Random.Bytes(100));

        // when
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then - the leftovers are deleted, and no upload is counted
        removed.Should().Be(0);
        (await _ListKeysAsync(_raw.Keys.WorkingSet(fileId))).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_keep_an_upload_whose_deadline_moved_although_the_old_marker_was_left_behind()
    {
        // given - a finished upload whose deadline moved, in a process that stopped before it deleted the old marker
        var clock = new FakeTimeProvider();
        var store = _CreateStore(clock);
        var replaced = clock.GetUtcNow().AddHours(1);
        var deadline = clock.GetUtcNow().AddDays(1);
        var fileId = await _CreateFinishedWithLeftoverMarkerAsync(store, replaced, deadline);
        clock.Advance(TimeSpan.FromHours(2));

        // when - a pass runs once the old marker is due
        var removedEarly = await store.RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken);

        // then - the record decides: the upload stays, and only the marker of its new deadline
        removedEarly.Should().Be(0);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().NotBeNull();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(deadline);
        (await _ListKeysAsync(_raw.Keys.ExpiringRoot)).Should().Equal(_raw.Keys.ExpiringMarker(fileId, deadline));

        // when - a pass runs after the new deadline
        clock.Advance(TimeSpan.FromDays(1));
        var removedLate = await store.RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        removedLate.Should().Be(1);
        (await _ListKeysAsync(_options.NormalizedPrefix)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_keep_an_upload_without_a_deadline_although_a_marker_was_left_behind()
    {
        // given - a finished upload the application kept, in a process that stopped before it deleted the marker
        var clock = new FakeTimeProvider();
        var store = _CreateStore(clock);
        var fileId = await _CreateFinishedWithLeftoverMarkerAsync(store, clock.GetUtcNow().AddHours(1), deadline: null);
        clock.Advance(TimeSpan.FromHours(2));

        // when
        var removed = await store.RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        removed.Should().Be(0);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().NotBeNull();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().BeNull();
        (await _ListKeysAsync(_raw.Keys.ExpiringRoot)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_never_move_an_absolute_expiry()
    {
        // given
        using var host = await TusS3TestHost.StartAsync(
            _client,
            _options,
            LoggerFactory,
            timeProvider: null,
            AbortToken,
            absoluteExpiration: true
        );
        var location = await host.CreateUploadAsync(20 * _MiB, metadata: null, AbortToken);
        var fileId = TusS3TestHost.FileIdOf(location);
        var created = (await _raw.ReadStateAsync(fileId, AbortToken))!.ExpiresAt;
        created.Should().NotBeNull();

        // when
        await _PatchAsync(host, location, Faker.Random.Bytes(1000), offset: 0);
        await _PatchAsync(host, location, Faker.Random.Bytes(1000), offset: 1000);

        // then
        var state = (await _raw.ReadStateAsync(fileId, AbortToken))!;
        state.ExpiresAt.Should().Be(created);
        state.SlidingExpirationWindow.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_fold_the_sliding_refresh_into_the_append_after_the_first_patch()
    {
        // given - a first PATCH, after which tusdotnet's refresh shows the 30-minute window
        using var host = await TusS3TestHost.StartAsync(
            _client,
            _options,
            LoggerFactory,
            timeProvider: null,
            AbortToken
        );
        var location = await host.CreateUploadAsync(20 * _MiB, metadata: null, AbortToken);
        var fileId = TusS3TestHost.FileIdOf(location);
        await _PatchAsync(host, location, Faker.Random.Bytes(1000), offset: 0);
        var first = (await _raw.ReadStateAsync(fileId, AbortToken))!;
        first.SlidingExpirationWindow.Should().BeCloseTo(TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5));
        _client.Gate.Reset();

        // when
        using var patch = await host.PatchAsync(location, Faker.Random.Bytes(1000), 1000, AbortToken);

        // then - read the state, write the segment, commit: the refresh made no write of its own
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _client.Gate.Count(S3Operation.PutObject).Should().Be(2);
        _client.Gate.TotalRequests.Should().Be(3);

        // and the commit moved the expiry to what tusdotnet reported
        var second = (await _raw.ReadStateAsync(fileId, AbortToken))!;
        second.ExpiresAt.Should().BeAfter(first.ExpiresAt!.Value);
        var reported = DateTimeOffset.Parse(
            patch.Headers.GetValues("Upload-Expires").Single(),
            CultureInfo.InvariantCulture
        );
        second.ExpiresAt.Should().BeCloseTo(reported, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public virtual async Task should_remove_an_expired_upload_through_the_registered_cleanup_job()
    {
        // given - an expired upload, and a host wired as an application wires the store and the cleanup job
        var fileId = await _CreateIncompleteAsync(_CreateStore(timeProvider: null), 1000, Faker.Random.Bytes(300));
        await _CreateStore(timeProvider: null).SetExpirationAsync(fileId, _FarPast, AbortToken);
        var firstPass = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = new HostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton(_client.S3);
            services.AddHeadlessTus(tus =>
                tus.UseS3(options =>
                    {
                        options.Bucket = _options.Bucket;
                        options.Prefix = _options.Prefix;
                        options.Provider = _options.Provider;
                    })
                    .ConfigureExpiredUploadsCleanup(options => options.Interval = TimeSpan.FromHours(1))
            );
            // The cleanup job sweeps the host's store, so wrapping that registration reports the pass it runs.
            services.Replace(
                ServiceDescriptor.Singleton<ITusStore>(provider => new PassReportingStore(
                    provider.GetRequiredService<TusS3Store>(),
                    firstPass
                ))
            );
        });

        using var host = builder.Build();

        // when - the job's first pass runs at startup
        await host.StartAsync(AbortToken);
        var removed = await firstPass.Task.Bounded();
        await host.StopAsync(AbortToken);

        // then
        removed.Should().Be(1);
        (await _ListKeysAsync(_raw.Keys.WorkingSet(fileId))).Should().BeEmpty();
    }

    private TusS3Store _CreateStore(TimeProvider? timeProvider)
    {
        return new TusS3Store(_client.S3, _options, loggerFactory: LoggerFactory, timeProvider: timeProvider);
    }

    private static async Task<string> _CreateIncompleteAsync(TusS3Store store, long length, byte[] content)
    {
        var fileId = await store.CreateFileAsync(length, metadata: null, AbortToken);

        await using var stream = new MemoryStream(content);
        await store.AppendDataAsync(fileId, stream, AbortToken);

        return fileId;
    }

    /// <summary>
    /// Finishes an upload with the deadline <paramref name="replaced"/>, then changes it to
    /// <paramref name="deadline"/> and stops once the record says so, before the old marker is deleted.
    /// </summary>
    private async Task<string> _CreateFinishedWithLeftoverMarkerAsync(
        TusS3Store store,
        DateTimeOffset replaced,
        DateTimeOffset? deadline
    )
    {
        var fileId = await _CreateIncompleteAsync(store, 300, Faker.Random.Bytes(300));
        (await store.SetRetentionDeadlineAsync(fileId, replaced, AbortToken)).Should().BeTrue();
        _client.Gate.FailWhen(static request => S3Operation.Of(request) is S3Operation.DeleteObject);
        var stopped = () => store.SetRetentionDeadlineAsync(fileId, deadline, AbortToken);
        await stopped.Should().ThrowAsync<AmazonS3Exception>();
        _client.Gate.FailWhen(null);
        (await _ListKeysAsync(_raw.Keys.ExpiringRoot)).Should().Contain(_raw.Keys.ExpiringMarker(fileId, replaced));

        return fileId;
    }

    private static async Task _PatchAsync(TusS3TestHost host, string location, byte[] body, long offset)
    {
        using var response = await host.PatchAsync(location, body, offset, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private Task _MarkCompletingAsync(string fileId, DateTimeOffset expiresBeforeCompleting)
    {
        return _raw.RewriteStateAsync(
            fileId,
            state =>
            {
                state.Status = TusS3UploadStatus.Completing;
                state.PreFinalOffset = state.Offset;
                state.ExpiresAtBeforeCompleting = expiresBeforeCompleting;
                state.ExpiresAt = expiresBeforeCompleting;
            },
            AbortToken
        );
    }

    private async Task _PutAsync(string key, byte[] content)
    {
        await using var body = new MemoryStream(content);
        var request = new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            InputStream = body,
            AutoCloseStream = false,
        };
        TusS3RequestPresets.Apply(request, _client.Provider);

        await _client.S3.PutObjectAsync(request, AbortToken);
    }

    private async Task<string> _InitiateMultipartUploadAsync(string key)
    {
        var response = await _client.S3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = _options.Bucket, Key = key },
            AbortToken
        );

        return response.UploadId;
    }

    private async Task<List<string>> _ListKeysAsync(string prefix)
    {
        var response = await _client.S3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = prefix },
            AbortToken
        );

        return [.. (response.S3Objects ?? []).Select(o => o.Key)];
    }

    private async Task<DateTimeOffset> _ReadInitiatedAsync(string key, string uploadId)
    {
        var upload = (await _ListMultipartUploadsAsync(key)).Single(u =>
            string.Equals(u.UploadId, uploadId, StringComparison.Ordinal)
        );

        return new DateTimeOffset(upload.Initiated!.Value.NormalizeToUtc());
    }

    private async Task<List<string>> _ListMultipartUploadIdsAsync(string key)
    {
        return [.. (await _ListMultipartUploadsAsync(key)).Select(u => u.UploadId)];
    }

    private async Task<List<MultipartUpload>> _ListMultipartUploadsAsync(string key)
    {
        var response = await _client.S3.ListMultipartUploadsAsync(
            new ListMultipartUploadsRequest { BucketName = _options.Bucket, Prefix = key },
            AbortToken
        );

        return [.. (response.MultipartUploads ?? []).Where(u => string.Equals(u.Key, key, StringComparison.Ordinal))];
    }

    // Forwards to the store and reports the first pass's result, so the test waits on the job instead of a delay.
    private sealed class PassReportingStore(TusS3Store inner, TaskCompletionSource<int> firstPass)
        : ITusStore,
            ITusExpirationStore
    {
        public Task<long> AppendDataAsync(string fileId, Stream stream, CancellationToken cancellationToken) =>
            inner.AppendDataAsync(fileId, stream, cancellationToken);

        public Task<bool> FileExistAsync(string fileId, CancellationToken cancellationToken) =>
            inner.FileExistAsync(fileId, cancellationToken);

        public Task<long?> GetUploadLengthAsync(string fileId, CancellationToken cancellationToken) =>
            inner.GetUploadLengthAsync(fileId, cancellationToken);

        public Task<long> GetUploadOffsetAsync(string fileId, CancellationToken cancellationToken) =>
            inner.GetUploadOffsetAsync(fileId, cancellationToken);

        public Task SetExpirationAsync(string fileId, DateTimeOffset expires, CancellationToken cancellationToken) =>
            inner.SetExpirationAsync(fileId, expires, cancellationToken);

        public Task<DateTimeOffset?> GetExpirationAsync(string fileId, CancellationToken cancellationToken) =>
            inner.GetExpirationAsync(fileId, cancellationToken);

        public Task<IEnumerable<string>> GetExpiredFilesAsync(CancellationToken cancellationToken) =>
            inner.GetExpiredFilesAsync(cancellationToken);

        public async Task<int> RemoveExpiredFilesAsync(CancellationToken cancellationToken)
        {
            var removed = await inner.RemoveExpiredFilesAsync(cancellationToken);
            firstPass.TrySetResult(removed);

            return removed;
        }
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsExpirationSweepTests(TusS3RustFsFixture fixture) : ExpirationSweepTestsBase(fixture)
{
    [Fact]
    public override Task should_abort_only_an_old_multipart_upload_its_upload_does_not_record() =>
        base.should_abort_only_an_old_multipart_upload_its_upload_does_not_record();
}

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackExpirationSweepTests(TusS3LocalStackFixture fixture) : ExpirationSweepTestsBase(fixture)
{
    [Fact]
    public override Task should_abort_only_an_old_multipart_upload_its_upload_does_not_record() =>
        base.should_abort_only_an_old_multipart_upload_its_upload_does_not_record();
}
