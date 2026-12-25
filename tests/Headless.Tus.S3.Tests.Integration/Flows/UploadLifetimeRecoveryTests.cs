// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Time.Testing;
using Tests.TestSetup;

namespace Tests.Flows;

/// <summary>
/// What a process that stops between two storage requests leaves of an upload's expiry and removal deadline, and that
/// a cleanup pass or the client's repeated request then finishes the job. A stopped process sends nothing more, so
/// the request gate refuses everything after the last request that went through. Each test owns a key prefix, because
/// a pass covers its whole prefix.
/// </summary>
public abstract class UploadLifetimeRecoveryTestsBase(IS3TestBackend backend) : TestBase
{
    private const int _MiB = 1024 * 1024;
    private static readonly TimeSpan _Expiration = TimeSpan.FromHours(24);

    private readonly S3TestClient _client = backend.CreateClient();

    // wall-clock: tusdotnet computes an upload's expiry from the system clock, so the store's clock starts there too.
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = TusS3StoreFactory.Bucket,
        Prefix = $"lifetimes-{Guid.NewGuid():N}/",
        PartSize = 5 * _MiB,
    };

    private TusS3RawObjects _raw = null!;
    private TusS3UploadEndpointHost? _host;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
        _raw = new TusS3RawObjects(_client, _options);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _Restart();

        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        _client.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(300, false)]
    [InlineData(300, true)]
    [InlineData(6 * _MiB, false)]
    [InlineData(6 * _MiB, true)]
    public virtual async Task should_remove_a_finished_upload_whose_process_stopped_after_its_record(
        int length,
        bool isSealed
    )
    {
        // given - an upload of one write or of several parts, and a process that stops once the completed record is
        // written, before or after the state is sealed
        var host = await _StartHostAsync(retention: TimeSpan.FromDays(2));
        var content = Faker.Random.Bytes(length);
        var location = await host.CreateUploadAsync(content.Length, AbortToken);
        var fileId = TusS3TestHost.FileIdOf(location);
        var isRecorded = false;
        _StopAfter(request =>
        {
            var isSeal = isRecorded && _IsWriteOf(request, _raw.Keys.Info(fileId));
            isRecorded |= _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId));

            return isSealed ? isSeal : isRecorded;
        });
        using (await host.PatchAsync(location, content, 0, AbortToken)) { }

        _client.Gate.Count(S3Operation.CompleteMultipartUpload).Should().Be(length > _options.PartSize ? 1 : 0);

        // then - the record has the deadline, and the marker a pass finds it by
        _Restart();
        var deadline = _clock.GetUtcNow().AddDays(2);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().Be(deadline);
        (await _ListMarkersAsync()).Should().Equal(_raw.Keys.ExpiringMarker(fileId, deadline));
        (await host.Store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(isSealed ? deadline : null);

        // when - a pass runs after it
        _clock.Advance(TimeSpan.FromDays(2) + TimeSpan.FromMinutes(1));
        var removed = await _RunPassAsync(host.Store);

        // then
        removed.Should().ContainSingle().Which.FileId.Should().Be(fileId);
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_finish_a_repeated_last_request_after_the_first_deadline_passed(bool isRecorded)
    {
        // given - a process that stops while it records the finished upload, before or after the completed record
        var host = await _StartHostAsync(retention: TimeSpan.FromHours(1));
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length, AbortToken);
        var fileId = TusS3TestHost.FileIdOf(location);
        var recordKey = _raw.Keys.CompletedRecord(fileId);

        if (isRecorded)
        {
            _StopAfter(request => _IsWriteOf(request, recordKey));
        }
        else
        {
            _client.Gate.FailWhen(request => _IsWriteOf(request, recordKey));
        }

        using (var interrupted = await host.PatchAsync(location, content, 0, AbortToken))
        {
            interrupted.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }

        _Restart();
        (await _raw.ReadStateAsync(fileId, AbortToken))!.Status.Should().Be(TusS3UploadStatus.Committing);

        // when - the deadline of that attempt passes, and a pass runs
        _clock.Advance(TimeSpan.FromHours(2));
        var keys = await _ListKeysAsync();
        var recordReads = 0;
        _client.Gate.FailWhen(request =>
        {
            if (
                string.Equals(S3Operation.Of(request), S3Operation.GetObject, StringComparison.Ordinal)
                && _IsRequestOf(request, recordKey)
            )
            {
                Interlocked.Increment(ref recordReads);
            }

            return false;
        });
        var removed = await _RunPassAsync(host.Store);
        _Restart();

        // then - the state alone makes it leave the upload and its marker: a record read before the state could miss a
        // completion that lands in between
        removed.Should().BeEmpty();
        recordReads.Should().Be(0);
        (await _ListKeysAsync()).Should().Equal(keys);

        // when - the client re-sends its last request
        using (var repeated = await host.PatchAsync(location, content, 0, AbortToken))
        {
            repeated.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // then - the upload is readable and stays for its whole retention, counted from now
        var deadline = _clock.GetUtcNow().AddHours(1);
        (await _RunPassAsync(host.Store)).Should().BeEmpty();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().Be(deadline);
        (await _ListMarkersAsync()).Should().Equal(_raw.Keys.ExpiringMarker(fileId, deadline));

        // and no longer
        _clock.Advance(TimeSpan.FromHours(1));
        (await _RunPassAsync(host.Store)).Should().ContainSingle().Which.IsFinished.Should().BeTrue();
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_keep_the_finished_upload_when_two_requests_resume_its_completion()
    {
        // given - a completion that stopped before its record, and a first request that resumes it and is held at the
        // state it writes
        var host = await _StartHostAsync(retention: TimeSpan.FromHours(1));
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length, AbortToken);
        var fileId = TusS3TestHost.FileIdOf(location);
        _client.Gate.FailWhen(request => _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId)));
        using (await host.PatchAsync(location, content, 0, AbortToken)) { }

        _Restart();
        var deadline = _clock.GetUtcNow().AddHours(1);
        _client.Gate.Arm(request => _IsWriteOf(request, _raw.Keys.Info(fileId)));
        var first = _AppendOnAnotherHostAsync(fileId, content);
        await _client.Gate.WaitForArrivalAsync(AbortToken);
        _client.Gate.Disarm();

        // when - a second request on another host finishes the upload before the first goes on
        await _AppendOnAnotherHostAsync(fileId, content);
        _client.Gate.ReleaseOne();
        var resumed = async () => await first;

        // then - the first fails, and takes nothing from the finished upload
        await resumed.Should().ThrowAsync<AmazonS3Exception>();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().Be(deadline);
        (await _ListMarkersAsync()).Should().Equal(_raw.Keys.ExpiringMarker(fileId, deadline));
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_write_the_marker_of_a_deadline_an_earlier_attempt_chose_before_the_record()
    {
        // given - a completion with a deadline that stopped before its record, and whose marker is gone
        var host = await _StartHostAsync(retention: TimeSpan.FromHours(1));
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length, AbortToken);
        var fileId = TusS3TestHost.FileIdOf(location);
        _client.Gate.FailWhen(request => _IsWriteOf(request, _raw.Keys.CompletedRecord(fileId)));
        using (await host.PatchAsync(location, content, 0, AbortToken)) { }

        _Restart();
        var deadline = _clock.GetUtcNow().AddHours(1);
        var marker = _raw.Keys.ExpiringMarker(fileId, deadline);
        await _client.S3.DeleteObjectAsync(_options.Bucket, marker, AbortToken);

        // when - a caller outside any endpoint, so with no retention of its own, finishes the upload
        await _AppendOnAnotherHostAsync(fileId, content);

        // then - the deadline stays, and has its marker again
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().Be(deadline);
        (await _ListMarkersAsync()).Should().Equal(marker);
    }

    [Fact]
    public virtual async Task should_remove_an_upload_whose_process_stopped_right_after_the_creation()
    {
        // given
        var host = await _StartHostAsync();
        _StopAfter(static request =>
            string.Equals(S3Operation.Of(request), S3Operation.PutObject, StringComparison.Ordinal)
        );

        // when - the creating write is the last one
        using (await host.CreateAsync(uploadLength: 300, AbortToken)) { }

        // then - it carries the endpoint's expiry
        _Restart();
        var stateKey = (await _ListKeysAsync()).Should().ContainSingle().Subject;
        var fileId = stateKey[_raw.Keys.WorkingSetRoot.Length..stateKey.LastIndexOf('/', StringComparison.Ordinal)];
        var state = await _raw.ReadStateAsync(fileId, AbortToken);
        state!.ExpiresAt.Should().Be(_clock.GetUtcNow() + _Expiration);

        // and a pass keeps the upload until then
        _clock.Advance(_Expiration - TimeSpan.FromMinutes(1));
        (await _RunPassAsync(host.Store)).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await _RunPassAsync(host.Store)).Should().ContainSingle().Which.FileId.Should().Be(fileId);
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_remove_an_empty_upload_whose_process_stopped_while_finishing_it(bool isCommitting)
    {
        // given - a process that stops before the completed record, or already after the empty object
        var host = await _StartHostAsync(retention: TimeSpan.FromHours(1));

        if (isCommitting)
        {
            _client.Gate.FailWhen(static request =>
                _KeyOf(request).Contains(TusS3Keys.CompletedFolder, StringComparison.Ordinal)
            );
        }
        else
        {
            _StopAfter(_IsWriteOfAFinishedObject);
        }

        using (var created = await host.CreateAsync(uploadLength: 0, AbortToken))
        {
            created.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }

        _Restart();
        (await _ListKeysAsync()).Should().NotBeEmpty();

        // when - its expiry and the time a completion may take have passed
        _clock.Advance(_Expiration + TimeSpan.FromHours(1));
        var removed = await _RunPassAsync(host.Store);

        // then
        removed.Should().ContainSingle();
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_remove_an_interrupted_empty_upload_a_day_later_without_an_endpoint_window()
    {
        // given - a store nobody told how long to keep an upload, stopped after the empty object
        var store = _CreateStore();
        _StopAfter(_IsWriteOfAFinishedObject);
        var create = () => store.CreateFileAsync(0, metadata: null, AbortToken);
        await create.Should().ThrowAsync<AmazonS3Exception>();
        _Restart();

        // when, then
        _clock.Advance(TimeSpan.FromHours(23));
        (await _RunPassAsync(store)).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromHours(1));
        (await _RunPassAsync(store)).Should().ContainSingle();
        (await _ListKeysAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public virtual async Task should_leave_no_working_set_of_an_empty_upload(int? retentionHours)
    {
        // given
        TimeSpan? retention = retentionHours is { } hours ? TimeSpan.FromHours(hours) : null;
        var host = await _StartHostAsync(retention);

        // when
        var fileId = TusS3TestHost.FileIdOf(await host.CreateUploadAsync(uploadLength: 0, AbortToken));

        // then - an empty object, its record, and the marker of a deadline the endpoint asked for
        var deadline = _clock.GetUtcNow() + retention;
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().BeEmpty();
        (await _raw.ReadCompletedRecordAsync(fileId, AbortToken))!.ExpiresAt.Should().Be(deadline);
        List<string> expected = [_raw.Keys.FinishedObject(fileId), _raw.Keys.CompletedRecord(fileId)];

        if (deadline is { } expiresAt)
        {
            expected.Add(_raw.Keys.ExpiringMarker(fileId, expiresAt));
        }

        (await _ListKeysAsync()).Should().BeEquivalentTo(expected);
    }

    private async Task<TusS3UploadEndpointHost> _StartHostAsync(TimeSpan? retention = null)
    {
        _host = await TusS3UploadEndpointHost.StartAsync(
            _client,
            _options,
            LoggerProvider,
            _clock,
            options =>
            {
                options.MaxSize = 10 * _MiB;
                options.Expiration = _Expiration;
                options.FinishedUploadRetention = retention;
            },
            AbortToken
        );

        return _host;
    }

    private TusS3Store _CreateStore()
    {
        return new TusS3Store(_client.S3, _options, loggerFactory: LoggerFactory, timeProvider: _clock);
    }

    /// <summary>Sends the bytes to a store of its own that no endpoint told how long to keep the upload.</summary>
    private async Task _AppendOnAnotherHostAsync(string fileId, byte[] content)
    {
        await using var body = new MemoryStream(content);
        await _CreateStore().AppendDataAsync(fileId, body, AbortToken);
    }

    /// <summary>Refuses every request after the first one <paramref name="isLast" /> matches, which goes through.</summary>
    private void _StopAfter(Func<HttpRequestMessage, bool> isLast)
    {
        var stopped = false;
        _client.Gate.FailWhen(request =>
        {
            if (stopped)
            {
                return true;
            }

            stopped = isLast(request);

            return false;
        });
    }

    /// <summary>Lets requests through again, as a process that starts after the one that stopped.</summary>
    private void _Restart()
    {
        _client.Gate.FailWhen(null);
    }

    private static string _KeyOf(HttpRequestMessage request)
    {
        return request.RequestUri?.AbsolutePath ?? "";
    }

    private static bool _IsRequestOf(HttpRequestMessage request, string key)
    {
        return _KeyOf(request).EndsWith(key, StringComparison.Ordinal);
    }

    private static bool _IsWriteOf(HttpRequestMessage request, string key)
    {
        return S3Operation.Of(request) is S3Operation.PutObject or S3Operation.CopyObject && _IsRequestOf(request, key);
    }

    // Every other object the store writes lies in one of its dot folders.
    private static bool _IsWriteOfAFinishedObject(HttpRequestMessage request)
    {
        return string.Equals(S3Operation.Of(request), S3Operation.PutObject, StringComparison.Ordinal)
            && !_KeyOf(request).Contains("/.", StringComparison.Ordinal);
    }

    private static async Task<List<TusExpiredUpload>> _RunPassAsync(ITusUploadLifecycleStore store)
    {
        var offered = new List<TusExpiredUpload>();
        await store.RemoveExpiredUploadsAsync(
            (upload, _) =>
            {
                offered.Add(upload);

                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        return offered;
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

        return [.. (response.S3Objects ?? []).Select(static o => o.Key)];
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsUploadLifetimeRecoveryTests(TusS3RustFsFixture fixture)
    : UploadLifetimeRecoveryTestsBase(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackUploadLifetimeRecoveryTests(TusS3LocalStackFixture fixture)
    : UploadLifetimeRecoveryTestsBase(fixture);
