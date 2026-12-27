// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing;
using Headless.Testing.Tests;
using StackExchange.Redis;

namespace Tests.ReaderWriterLocks;

[Collection<RedisTestFixture>]
public sealed class RedisReaderWriterLockStorageTests(RedisTestFixture fixture) : TestBase
{
    private IDistributedReadWriteLockStorage _Storage => fixture.ReaderWriterLockStorage;
    private IDatabase _Db => fixture.ConnectionMultiplexer.GetDatabase();

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.FlushAllAsync(AbortToken);
    }

    [Fact]
    public async Task should_allow_multiple_concurrent_readers()
    {
        // given
        var resource = _NewResource();
        var lockIds = Enumerable.Range(0, 10).Select(_ => _NewId()).ToArray();

        // when
        var results = await Task.WhenAll(lockIds.Select(leaseId => _AcquireReadAsync(resource, leaseId).AsTask()));

        // then
        results.Should().OnlyContain(x => x);
        (await _Storage.GetReaderCountAsync(resource, AbortToken)).Should().Be(10);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_block_reader_when_writer_key_is_occupied(bool waitingMarker)
    {
        // given
        var resource = _NewResource();
        var writerId = _NewId();
        var value = waitingMarker ? DistributedLockCoreHelpers.GetWriterWaitingId(writerId) : writerId;
        await _Db.StringSetAsync(_WriterKey(resource), value, TimeSpan.FromMinutes(1));

        // when
        var result = await _AcquireReadAsync(resource, _NewId());

        // then
        result.Should().BeFalse();
        (await _Storage.GetReaderCountAsync(resource, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_claim_waiting_marker_while_readers_exist_and_promote_after_drain()
    {
        // given
        var resource = _NewResource();
        var readerId = _NewId();
        var writerId = _NewId();
        var waitingId = DistributedLockCoreHelpers.GetWriterWaitingId(writerId);
        await _AcquireReadAsync(resource, readerId);

        // when — while a reader is held, writer plants its waiting marker
        var queued = await _AcquireWriteAsync(resource, writerId);

        queued.Should().BeFalse();
        (await _Db.StringGetAsync(_WriterKey(resource))).ToString().Should().Be(waitingId);
        (await _Storage.IsWriteLockedAsync(resource, AbortToken)).Should().BeFalse();

        // and once the reader drains, the waiting writer promotes itself to a real writer
        await _Storage.ReleaseReadAsync(resource, readerId, AbortToken);
        var promoted = await _AcquireWriteAsync(resource, writerId);

        // then
        promoted.Should().BeTrue();
        (await _Storage.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
        (await _Storage.ValidateWriteAsync(resource, writerId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_extend_read_ttl_without_shortening()
    {
        // given
        var resource = _NewResource();
        var readerId = _NewId();
        await _AcquireReadAsync(resource, readerId, TimeSpan.FromSeconds(10));
        var expiryBefore = (long)await _Db.HashGetAsync(_ReaderKey(resource), readerId);

        // when
        var result = await _Storage.TryExtendReadAsync(resource, readerId, TimeSpan.FromSeconds(1), AbortToken);
        var expiryAfter = (long)await _Db.HashGetAsync(_ReaderKey(resource), readerId);

        // then - the reader's own expiry, not just the hash key's safety TTL, keeps the later deadline
        result.Should().BeTrue();
        expiryAfter.Should().Be(expiryBefore);
    }

    [Fact]
    public async Task should_extend_write_ttl_without_shortening()
    {
        // given
        var resource = _NewResource();
        var writerId = _NewId();
        await _AcquireWriteAsync(resource, writerId, TimeSpan.FromSeconds(10));

        // when
        var result = await _Storage.TryExtendWriteAsync(resource, writerId, TimeSpan.FromSeconds(1), AbortToken);
        var ttl = await _Db.KeyTimeToLiveAsync(_WriterKey(resource));

        // then
        result.Should().BeTrue();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task should_release_writer_or_waiting_marker_only_for_matching_id()
    {
        // given
        var resource = _NewResource();
        var writerId = _NewId();
        var waitingId = DistributedLockCoreHelpers.GetWriterWaitingId(writerId);
        await _Db.StringSetAsync(_WriterKey(resource), waitingId);

        // when
        await _Storage.ReleaseWriteAsync(resource, _NewId(), AbortToken);
        var afterWrongRelease = await _Db.StringGetAsync(_WriterKey(resource));
        await _Storage.ReleaseWriteAsync(resource, writerId, AbortToken);
        var existsAfterCorrectRelease = await _Db.KeyExistsAsync(_WriterKey(resource));

        // then
        afterWrongRelease.ToString().Should().Be(waitingId);
        existsAfterCorrectRelease.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_false_for_try_extend_read_when_reader_id_not_in_set()
    {
        // given - empty reader set; the caller's id was never granted.
        var resource = _NewResource();

        // when
        var result = await _Storage.TryExtendReadAsync(resource, _NewId(), TimeSpan.FromMinutes(1), AbortToken);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_be_idempotent_for_release_read()
    {
        // given - never acquired, then release twice. Both must be no-ops.
        var resource = _NewResource();
        var readerId = _NewId();

        // when & then - neither call may throw
        await _Storage.ReleaseReadAsync(resource, readerId, AbortToken);
        await _Storage.ReleaseReadAsync(resource, readerId, AbortToken);

        // and after granting + releasing twice, the second is still a no-op.
        await _AcquireReadAsync(resource, readerId);
        await _Storage.ReleaseReadAsync(resource, readerId, AbortToken);
        await _Storage.ReleaseReadAsync(resource, readerId, AbortToken);
        (await _Storage.GetReaderCountAsync(resource, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_grant_only_one_concurrent_try_acquire_write()
    {
        // given
        var resource = _NewResource();
        var writers = Enumerable.Range(0, 10).Select(_ => _NewId()).ToArray();

        // when - race writers against a clean state.
        var results = await Task.WhenAll(writers.Select(id => _AcquireWriteAsync(resource, id).AsTask()));

        // then - exactly one winner owns the write lock.
        results.Count(x => x).Should().Be(1);
        var winnerId = writers[Array.IndexOf(results, value: true)];
        (await _Storage.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
        (await _Storage.ValidateWriteAsync(resource, winnerId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_extend_write_only_when_id_matches_and_refresh_ttl()
    {
        // given
        var resource = _NewResource();
        var writerId = _NewId();
        await _AcquireWriteAsync(resource, writerId, TimeSpan.FromSeconds(10));

        // when - wrong id is rejected; correct id refreshes TTL.
        var wrongResult = await _Storage.TryExtendWriteAsync(resource, _NewId(), TimeSpan.FromSeconds(30), AbortToken);
        var rightResult = await _Storage.TryExtendWriteAsync(resource, writerId, TimeSpan.FromSeconds(60), AbortToken);
        var ttl = await _Db.KeyTimeToLiveAsync(_WriterKey(resource));

        // then
        wrongResult.Should().BeFalse();
        rightResult.Should().BeTrue();
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Writers may hold infinite leases, so a null TTL must PERSIST the writer key. Leaving the previous
    /// finite TTL armed while reporting success lets the key expire under a writer that believes it holds
    /// a non-expiring lease — a silent mutual-exclusion violation. Mirrors the in-memory sibling
    /// (<c>should_keep_writer_lease_infinite_when_reader_writer_storage_extended_with_null_ttl</c>).
    /// </summary>
    [Fact]
    public async Task should_clear_writer_key_expiry_when_extended_with_null_ttl()
    {
        // given - a writer holding a finite lease.
        var resource = _NewResource();
        var writerId = _NewId();
        (await _AcquireWriteAsync(resource, writerId, TimeSpan.FromSeconds(30))).Should().BeTrue();
        (await _Db.KeyTimeToLiveAsync(_WriterKey(resource))).Should().NotBeNull();

        // when - renewed to an infinite lease.
        var extended = await _Storage.TryExtendWriteAsync(resource, writerId, ttl: null, AbortToken);

        // then - the lease really is non-expiring, not just reported as one.
        extended.Should().BeTrue();
        (await _Db.KeyTimeToLiveAsync(_WriterKey(resource))).Should().BeNull();
        (await _Storage.ValidateWriteAsync(resource, writerId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_report_reader_presence_and_exact_count()
    {
        // given
        var resource = _NewResource();
        var lockIds = Enumerable.Range(0, 3).Select(_ => _NewId()).ToArray();
        (await _Storage.IsReadLockedAsync(resource, AbortToken)).Should().BeFalse();
        (await _Storage.GetReaderCountAsync(resource, AbortToken)).Should().Be(0);

        // when
        foreach (var id in lockIds)
        {
            await _AcquireReadAsync(resource, id);
        }

        // then
        (await _Storage.IsReadLockedAsync(resource, AbortToken)).Should().BeTrue();
        (await _Storage.GetReaderCountAsync(resource, AbortToken)).Should().Be(3);

        await _Storage.ReleaseReadAsync(resource, lockIds[0], AbortToken);
        (await _Storage.IsReadLockedAsync(resource, AbortToken)).Should().BeTrue();
        (await _Storage.GetReaderCountAsync(resource, AbortToken)).Should().Be(2);

        await _Storage.ReleaseReadAsync(resource, lockIds[1], AbortToken);
        await _Storage.ReleaseReadAsync(resource, lockIds[2], AbortToken);
        (await _Storage.IsReadLockedAsync(resource, AbortToken)).Should().BeFalse();
        (await _Storage.GetReaderCountAsync(resource, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_report_is_write_locked_true_only_for_real_writer_not_waiting_marker()
    {
        // given - plant the waiting marker first. IsWriteLocked must still be false.
        var resource = _NewResource();
        var writerId = _NewId();
        await _Db.StringSetAsync(_WriterKey(resource), DistributedLockCoreHelpers.GetWriterWaitingId(writerId));

        (await _Storage.IsWriteLockedAsync(resource, AbortToken)).Should().BeFalse();

        // when - promote to a real writer.
        await _Db.StringSetAsync(_WriterKey(resource), writerId);

        // then
        (await _Storage.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_return_false_for_validate_read_after_redis_ttl_expires()
    {
        // given - short TTL so Redis can drop the key inside test budget.
        var resource = _NewResource();
        var readerId = _NewId();
        await _AcquireReadAsync(resource, readerId, TimeSpan.FromSeconds(1));
        (await _Storage.ValidateReadAsync(resource, readerId, AbortToken)).Should().BeTrue();

        // when - ValidateReadAsync returns false as soon as the 1 s per-entry expiry passes on Redis's clock,
        // before the 2 s safety key TTL drops the readers HASH.
        await Eventually.UntilAsync(
            async ct => !await _Storage.ValidateReadAsync(resource, readerId, ct),
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: AbortToken,
            conditionExpression: "ValidateReadAsync to report false once the per-entry expiry passes"
        );

        // then - the 2 s safety key TTL still drops the unpruned HASH entry on Redis's clock.
        await Eventually.UntilAsync(
            async ct => await _Storage.GetReaderCountAsync(resource, ct) == 0,
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: AbortToken,
            conditionExpression: "Redis to drop the readers HASH once its key TTL passes"
        );
    }

    [Fact]
    public async Task should_refuse_extend_read_when_writer_waiting_marker_present()
    {
        // given - a reader is admitted, then a queued writer plants a marker.
        var resource = _NewResource();
        var readerId = _NewId();
        await _AcquireReadAsync(resource, readerId);
        await _AcquireWriteAsync(resource, _NewId());

        // when - the reader tries to extend.
        var extended = await _Storage.TryExtendReadAsync(resource, readerId, TimeSpan.FromMinutes(1), AbortToken);

        // then - the writer-preference guarantee forces extend to return false.
        extended.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_marker_alive_when_second_writer_arrives_and_first_cancels()
    {
        // given - first writer queues behind a reader and plants the marker.
        var resource = _NewResource();
        var writer1 = _NewId();
        await _AcquireReadAsync(resource, _NewId());
        await _AcquireWriteAsync(resource, writer1);

        // when - second writer arrives (refreshes with its own waitingId) and first writer cancels.
        var w2Queued = await _AcquireWriteAsync(resource, _NewId());
        await _Storage.ReleaseWriteAsync(resource, writer1, AbortToken);

        // then - the marker remains owned by writer2, so a new reader is blocked.
        w2Queued.Should().BeFalse();
        (await _AcquireReadAsync(resource, _NewId())).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_marker_alive_when_second_writer_probes_and_releases_while_first_writer_waits()
    {
        // given - a reader holds the lock and writer1 queues behind it, planting the waiting marker.
        var resource = _NewResource();
        var readerId = _NewId();
        var writer1 = _NewId();
        var writer2 = _NewId();
        await _AcquireReadAsync(resource, readerId);
        (await _AcquireWriteAsync(resource, writer1)).Should().BeFalse();

        // when - writer2 probes and then releases its attempt while writer1 is still waiting.
        (await _AcquireWriteAsync(resource, writer2)).Should().BeFalse();
        await _Storage.ReleaseWriteAsync(resource, writer2, AbortToken);

        // then - writer1's barrier remains active, blocking both new readers and reader extensions.
        (await _AcquireReadAsync(resource, _NewId())).Should().BeFalse();
        (await _Storage.TryExtendReadAsync(resource, readerId, TimeSpan.FromMinutes(1), AbortToken)).Should().BeFalse();

        // when - writer1 also cancels, the marker is removed and readers can enter again.
        await _Storage.ReleaseWriteAsync(resource, writer1, AbortToken);
        (await _AcquireReadAsync(resource, _NewId())).Should().BeTrue();
    }

    [Fact]
    public async Task should_return_false_from_validate_read_after_per_entry_expiry_while_hash_still_exists()
    {
        // given - short-lived reader1 and long-lived reader2 share the same readers hash, so Redis keeps the hash
        // alive well past reader1's 1s per-entry expiry.
        var resource = _NewResource();
        var shortReader = _NewId();
        var longReader = _NewId();
        await _AcquireReadAsync(resource, shortReader, TimeSpan.FromSeconds(1));
        await _AcquireReadAsync(resource, longReader, TimeSpan.FromMinutes(1));
        (await _Storage.ValidateReadAsync(resource, shortReader, AbortToken)).Should().BeTrue();

        // when / then - ValidateReadAsync checks the per-entry expiry against Redis TIME and reports false once 1s
        // elapses, even though the hash still contains shortReader's unpruned field.
        await Eventually.UntilAsync(
            async ct => !await _Storage.ValidateReadAsync(resource, shortReader, ct),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: AbortToken,
            conditionExpression: "ValidateReadAsync to report false once shortReader's per-entry expiry passes"
        );

        (await _Storage.ValidateReadAsync(resource, longReader, AbortToken)).Should().BeTrue();
        (await _Db.HashExistsAsync(_ReaderKey(resource), shortReader)).Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_readers_hash_persistent_when_infinite_reader_coexists_with_finite_reader_or_extend()
    {
        // Case 1: infinite reader first, then finite reader joins and infinite reader extends with finite TTL.
        var resource1 = _NewResource();
        var infiniteReader1 = _NewId();
        var finiteReader1 = _NewId();
        (await _Storage.TryAcquireReadAsync(resource1, infiniteReader1, ttl: null, AbortToken)).Should().BeTrue();
        (await _Storage.TryAcquireReadAsync(resource1, finiteReader1, TimeSpan.FromSeconds(1), AbortToken))
            .Should()
            .BeTrue();
        (await _Storage.TryExtendReadAsync(resource1, infiniteReader1, TimeSpan.FromSeconds(1), AbortToken))
            .Should()
            .BeTrue();

        (await _Db.KeyTimeToLiveAsync(_ReaderKey(resource1))).Should().BeNull();

        // Case 2: finite reader first, then infinite reader joins — hash must become persistent (PERSIST).
        var resource2 = _NewResource();
        (await _Storage.TryAcquireReadAsync(resource2, _NewId(), TimeSpan.FromSeconds(10), AbortToken))
            .Should()
            .BeTrue();
        (await _Db.KeyTimeToLiveAsync(_ReaderKey(resource2))).Should().NotBeNull();

        (await _Storage.TryAcquireReadAsync(resource2, _NewId(), ttl: null, AbortToken)).Should().BeTrue();
        (await _Db.KeyTimeToLiveAsync(_ReaderKey(resource2))).Should().BeNull();
    }

    [Fact]
    public async Task should_prune_zombie_reader_when_writer_acquires_after_per_entry_expiry()
    {
        // given - reader added with a 1s TTL but never released; writer arrives after expiry.
        var resource = _NewResource();
        await _AcquireReadAsync(resource, _NewId(), TimeSpan.FromSeconds(1));

        // Wait past the zombie's per-entry expiry; the Redis HASH still holds the field
        // because the per-entry expiry is enforced inside the Lua script, not by Redis itself.
        // real-wait: the per-entry expiry is judged inside the Lua script against Redis's TIME, which no fake clock moves
        await Task.Delay(TimeSpan.FromSeconds(2), AbortToken);

        // when - the writer acquires. The script must prune the expired entry before checking HLEN.
        var result = await _AcquireWriteAsync(resource, _NewId());

        // then
        result.Should().BeTrue();
        (await _Storage.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_resource_names_with_braces()
    {
        // when
        var act = () => _AcquireReadAsync("tenant:{bad}", _NewId()).AsTask();

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private ValueTask<bool> _AcquireReadAsync(string resource, string readerId, TimeSpan? ttl = null) =>
        _Storage.TryAcquireReadAsync(resource, readerId, ttl ?? TimeSpan.FromMinutes(1), AbortToken);

    private ValueTask<bool> _AcquireWriteAsync(string resource, string writerId, TimeSpan? ttl = null) =>
        _Storage.TryAcquireWriteAsync(
            resource,
            writerId,
            DistributedLockCoreHelpers.GetWriterWaitingId(writerId),
            ttl ?? TimeSpan.FromMinutes(1),
            cancellationToken: AbortToken
        );

    private static string _NewId() => Guid.NewGuid().ToString("N");

    private string _NewResource() => $"rw:{Faker.Random.AlphaNumeric(10)}";

    private static RedisKey _WriterKey(string resource) => "{" + resource + "}:writer";

    private static RedisKey _ReaderKey(string resource) => "{" + resource + "}:readers";
}
