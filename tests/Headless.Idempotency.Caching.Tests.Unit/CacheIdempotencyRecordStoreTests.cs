// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Caching;
using Headless.Idempotency;
using Headless.Idempotency.Caching;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// What the cache provider does beyond the shared conformance contract: it refuses every enlisted call, lets the cache
/// expiry stand in for the purge, keeps generations growing when the record or the counter is evicted, and handles the
/// autonomous recovery-point paths the enlisted conformance scenarios cover for the other providers.
/// </summary>
public sealed class CacheIdempotencyRecordStoreTests : TestBase
{
    private static readonly IdempotencyFingerprint _Fingerprint = IdempotencyFingerprint.Compute("request-a");
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _Retention = TimeSpan.FromHours(1);
    private const string _Contract = "test-result.v1";
    private const string _Prefix = "headless:idempotency:";

    [Fact]
    public async Task should_refuse_every_enlisted_call_and_write_nothing()
    {
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        var key = _Key();
        var admitted = await _AdmitAsync(operations, key);

        await using var unit = await factory.BeginAsync(cancellationToken: AbortToken);

        Func<Task>[] enlisted =
        [
            async () => await unit.Idempotency.AdmitAsync(_Key(), _Fingerprint, cancellationToken: AbortToken),
            async () => await unit.Idempotency.FenceAsync(admitted, AbortToken),
            async () =>
                await unit.Idempotency.SetRecoveryPointAsync(admitted, "step", _Bytes("x"), _Contract, AbortToken),
            async () =>
                await unit.Idempotency.CompleteAsync(admitted, _Bytes("r"), _Contract, cancellationToken: AbortToken),
            async () => await unit.Idempotency.ReleaseAsync(admitted, AbortToken),
            async () => await unit.Idempotency.AddTagsAsync(admitted, ["subject:1"], AbortToken),
            async () =>
                await unit.Idempotency.ReplaceResultAsync(key, _Bytes("r"), _Contract, cancellationToken: AbortToken),
            async () =>
                await unit.Idempotency.ReplaceResultsByTagAsync(
                    "subject:1",
                    _Bytes("r"),
                    _Contract,
                    cancellationToken: AbortToken
                ),
        ];

        foreach (var call in enlisted)
        {
            (await call.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should()
                .Contain("cannot commit or roll back with a unit of work");
        }

        unit.IsRetryPrevented.Should().BeFalse("a refused call never marks the unit");
        (await operations.RenewAsync(admitted, _Lease, AbortToken))
            .IsRenewed.Should()
            .BeTrue("the refused calls left the attempt's record as it was");
    }

    [Fact]
    public async Task should_delete_nothing_on_purge_because_the_cache_expiry_is_the_purge()
    {
        await using var services = _CreateServices();
        var store = services.GetRequiredService<IIdempotencyRecordStore>();

        (await store.PurgeAsync(TimeSpan.Zero, 100, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_keep_the_entry_until_the_later_of_its_retention_and_its_lease()
    {
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var cache = services.GetRequiredService<ICache>();
        var key = _Key();
        var cacheKey = CacheIdempotencyRecordStore.RecordKey(_Prefix, new IdempotencyRecordKey("", key));

        var admitted = await operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: TimeSpan.FromMinutes(30),
            retention: TimeSpan.FromMinutes(10),
            cancellationToken: AbortToken
        );

        (await cache.GetExpirationAsync(cacheKey, AbortToken))
            .Should()
            .BeGreaterThan(TimeSpan.FromMinutes(29), "a live attempt must still find its record when it completes");

        await operations.CompleteAsync(admitted, _Bytes("done"), _Contract, cancellationToken: AbortToken);

        (await cache.GetExpirationAsync(cacheKey, AbortToken))
            .Should()
            .BeLessThanOrEqualTo(TimeSpan.FromMinutes(30))
            .And.BeGreaterThan(TimeSpan.FromMinutes(9), "a completed record lives for its retention");
    }

    [Fact]
    public async Task should_admit_a_higher_generation_and_refuse_the_zombie_after_the_entry_was_evicted()
    {
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var cache = services.GetRequiredService<ICache>();
        var key = _Key();

        var first = await _AdmitAsync(operations, key);
        await cache.RemoveAsync(
            CacheIdempotencyRecordStore.RecordKey(_Prefix, new IdempotencyRecordKey("", key)),
            AbortToken
        );

        var second = await _AdmitAsync(operations, key);

        second.IsAdmitted.Should().BeTrue();
        second.IsTakeover.Should().BeFalse("an evicted record names no unfinished attempt");
        second.Generation.Should().BeGreaterThan(first.Generation!.Value, "generations come from the store counter");

        var zombie = async () =>
            await operations.CompleteAsync(first, _Bytes("zombie"), _Contract, cancellationToken: AbortToken);

        (await zombie.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);
    }

    [Fact]
    public async Task should_draw_above_the_record_generation_when_the_counter_was_evicted()
    {
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var cache = services.GetRequiredService<ICache>();
        var key = _Key();

        // Several draws first, so a restarted counter would repeat a generation this record already used.
        for (var i = 0; i < 3; i++)
        {
            await _AdmitAsync(operations, _Key());
        }

        var first = await operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: TimeSpan.FromSeconds(1),
            retention: _Retention,
            cancellationToken: AbortToken
        );
        await operations.ReleaseAsync(first, AbortToken);
        var released = await _AdmitAsync(operations, key);
        await cache.RemoveAsync(CacheIdempotencyRecordStore.GenerationKey(_Prefix), AbortToken);

        await operations.ReleaseAsync(released, AbortToken);
        var next = await _AdmitAsync(operations, key);

        next.Generation.Should().BeGreaterThan(released.Generation!.Value);
        (await operations.ReleaseAsync(released, AbortToken)).Should().Be(IdempotentLeaseStatus.Stale);

        // The counter was raised past the record, so the next draw anywhere does not repeat it.
        var other = await _AdmitAsync(operations, _Key());
        other.Generation.Should().BeGreaterThan(next.Generation!.Value);
    }

    [Fact]
    public async Task should_refuse_a_recovery_point_from_an_attempt_that_lost_the_key()
    {
        var time = new FakeTimeProvider();
        await using var services = _CreateServices(time);
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var key = _Key();

        var first = await operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: TimeSpan.FromSeconds(1),
            retention: _Retention,
            cancellationToken: AbortToken
        );
        time.Advance(TimeSpan.FromSeconds(1.2));

        var expired = async () =>
            await operations.SetRecoveryPointAsync(first, "late", _Bytes("x"), _Contract, AbortToken);

        (await expired.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Expired);

        var second = await _AdmitAsync(operations, key);
        second.IsTakeover.Should().BeTrue();
        second.RecoveryPoint.Should().BeNull("the refused point was never written");

        (await expired.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);
    }

    [Fact]
    public async Task should_refuse_expired_evicted_and_superseded_release_and_completion_with_matching_statuses()
    {
        var time = new FakeTimeProvider();
        await using var services = _CreateServices(time);
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var cache = services.GetRequiredService<ICache>();

        // Expired without takeover: CompleteAsync throws Expired, ReleaseAsync returns Expired.
        var expiredKey = _Key();
        var expired = await operations.AdmitAsync(
            expiredKey,
            _Fingerprint,
            leaseDuration: TimeSpan.FromSeconds(1),
            retention: _Retention,
            cancellationToken: AbortToken
        );
        time.Advance(TimeSpan.FromSeconds(1.2));

        var completeExpired = async () =>
            await operations.CompleteAsync(expired, _Bytes("late"), _Contract, cancellationToken: AbortToken);
        (await completeExpired.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Expired);
        (await operations.ReleaseAsync(expired, AbortToken)).Should().Be(IdempotentLeaseStatus.Expired);

        // Takeover then release: the superseded attempt sees Stale on CompleteAsync, SetRecoveryPointAsync, and ReleaseAsync.
        var takeover = await _AdmitAsync(operations, expiredKey);
        takeover.IsTakeover.Should().BeTrue();
        (await operations.ReleaseAsync(takeover, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);

        var completeSuperseded = async () =>
            await operations.CompleteAsync(expired, _Bytes("zombie"), _Contract, cancellationToken: AbortToken);
        (await completeSuperseded.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);

        var pointSuperseded = async () =>
            await operations.SetRecoveryPointAsync(expired, "zombie", _Bytes("z"), _Contract, AbortToken);
        (await pointSuperseded.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);

        (await operations.ReleaseAsync(expired, AbortToken)).Should().Be(IdempotentLeaseStatus.Stale);

        // Evicted: ReleaseAsync returns Stale.
        var evictedKey = _Key();
        var evicted = await _AdmitAsync(operations, evictedKey);
        await cache.RemoveAsync(
            CacheIdempotencyRecordStore.RecordKey(_Prefix, new IdempotencyRecordKey("", evictedKey)),
            AbortToken
        );
        (await operations.ReleaseAsync(evicted, AbortToken)).Should().Be(IdempotentLeaseStatus.Stale);
    }

    [Fact]
    public async Task should_hand_a_takeover_the_last_point_and_clear_it_on_completion()
    {
        var time = new FakeTimeProvider();
        await using var services = _CreateServices(time);
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var key = _Key();

        var first = await operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: TimeSpan.FromSeconds(1),
            retention: _Retention,
            cancellationToken: AbortToken
        );
        await operations.SetRecoveryPointAsync(first, "reserved", _Bytes("r-1"), _Contract, AbortToken);
        await operations.SetRecoveryPointAsync(first, "charged", _Bytes("c-1"), _Contract, AbortToken);
        time.Advance(TimeSpan.FromSeconds(1.2));

        var second = await _AdmitAsync(operations, key);

        second.IsTakeover.Should().BeTrue();
        second.RecoveryPoint!.Name.Should().Be("charged");
        Encoding.UTF8.GetString(second.RecoveryPoint.State.Span).Should().Be("c-1");

        await operations.CompleteAsync(second, _Bytes("done"), _Contract, cancellationToken: AbortToken);
        var replay = await _AdmitAsync(operations, key);

        replay.Disposition.Should().Be(IdempotentDisposition.Replay);
        replay.RecoveryPoint.Should().BeNull("a completion clears the point");
    }

    [Fact]
    public async Task should_resolve_a_named_cache_and_refuse_a_missing_one()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseInMemory();
            setup.AddNamed("records", static instance => instance.UseInMemory(static _ => { }));
        });
        services.AddHeadlessIdempotency(static setup => setup.UseCache(static o => o.CacheName = "records"));
        await using var provider = services.BuildServiceProvider();

        var key = _Key();
        await _AdmitAsync(provider.GetRequiredService<IIdempotentOperations>(), key);
        var cacheKey = CacheIdempotencyRecordStore.RecordKey(_Prefix, new IdempotencyRecordKey("", key));

        (await provider.GetRequiredKeyedService<ICache>("records").ExistsAsync(cacheKey, AbortToken)).Should().BeTrue();
        (await provider.GetRequiredService<ICache>().ExistsAsync(cacheKey, AbortToken)).Should().BeFalse();

        var missing = new ServiceCollection();
        missing.AddLogging();
        missing.AddHeadlessCaching(static setup => setup.UseInMemory());
        missing.AddHeadlessIdempotency(static setup => setup.UseCache(static o => o.CacheName = "absent"));
        await using var missingProvider = missing.BuildServiceProvider();

        var resolve = () => missingProvider.GetRequiredService<IIdempotencyRecordStore>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*'absent'*");
    }

    [Fact]
    public async Task should_refuse_a_named_multi_tier_cache()
    {
        // given - a cache that is neither tier, the shape a named hybrid instance registers
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddKeyedSingleton("records", Substitute.For<ICache>());
        services.AddHeadlessIdempotency(static setup => setup.UseCache(static o => o.CacheName = "records"));
        await using var provider = services.BuildServiceProvider();

        // when
        var resolve = () => provider.GetRequiredService<IIdempotencyRecordStore>();

        // then
        resolve.Should().Throw<InvalidOperationException>().WithMessage("*'records'*single-tier*");
    }

    [Fact]
    public async Task should_refuse_a_default_multi_tier_cache_when_no_remote_tier_is_registered()
    {
        // given - a default hybrid whose remote tier is a named instance registers no unkeyed IRemoteCache
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICache>());
        services.AddHeadlessIdempotency(static setup => setup.UseCache());
        await using var provider = services.BuildServiceProvider();

        // when
        var resolve = () => provider.GetRequiredService<IIdempotencyRecordStore>();

        // then
        resolve.Should().Throw<InvalidOperationException>().WithMessage("*default cache*RemoteCacheName*");
    }

    [Fact]
    public void should_name_use_cache_among_the_providers_when_none_is_chosen()
    {
        var none = () => new ServiceCollection().AddHeadlessIdempotency(static _ => { });

        none.Should().Throw<InvalidOperationException>().WithMessage("*`UseCache`*");
    }

    [Fact]
    public void should_refuse_a_second_provider_next_to_use_cache()
    {
        var both = () =>
            new ServiceCollection().AddHeadlessIdempotency(static setup =>
            {
                setup.UseCache();
                setup.UseCache();
            });

        both.Should().Throw<InvalidOperationException>().WithMessage("*exactly one storage provider*");
    }

    [Fact]
    public async Task should_prune_stale_tag_set_members_after_record_eviction()
    {
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var cache = services.GetRequiredService<ICache>();
        var evictedKey = _Key();
        var keptKey = _Key();
        const string tag = "subject:prune-test";

        var first = await _AdmitAsync(operations, evictedKey);
        await operations.AddTagAsync(first, tag, AbortToken);
        await operations.CompleteAsync(first, _Bytes("first"), _Contract, cancellationToken: AbortToken);

        var second = await _AdmitAsync(operations, keptKey);
        await operations.AddTagAsync(second, tag, AbortToken);
        await operations.CompleteAsync(second, _Bytes("second"), _Contract, cancellationToken: AbortToken);

        // Simulate cache eviction of the first record while the tag set still references both keys.
        await cache.RemoveAsync(
            CacheIdempotencyRecordStore.RecordKey(_Prefix, new IdempotencyRecordKey("", evictedKey)),
            AbortToken
        );

        var replaced = await operations.ReplaceResultsByTagAsync(
            tag,
            _Bytes("scrubbed"),
            _Contract,
            cancellationToken: AbortToken
        );
        replaced.Should().Be(1);

        var tagMembers = await cache.GetAllSetMembersAsync<string>(
            CacheIdempotencyRecordStore.TagKey(_Prefix, "", tag),
            AbortToken
        );
        tagMembers.Value.Should().Equal([keptKey], "evicted key was pruned from the tag set");
        Encoding
            .UTF8.GetString((await operations.GetResultAsync(keptKey, AbortToken))!.Payload.Span)
            .Should()
            .Be("scrubbed");
    }

    [Fact]
    public async Task should_find_the_result_by_its_tag_past_the_first_retention_when_a_completion_died_between_its_writes()
    {
        // given - a completion that keeps its result longer than the admission did, stopped after its first cache write
        var time = new FakeTimeProvider();
        await using var services = _CreateServices(time);
        var (cache, control) = InterleavedCache.Wrap(services.GetRequiredService<ICache>());
        await using var dyingServices = _CreateServices(time, cache);
        var dying = dyingServices.GetRequiredService<IIdempotentOperations>();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var key = _Key();
        const string tag = "subject:crash-test";

        var first = await _AdmitAsync(dying, key);
        await dying.AddTagAsync(first, tag, AbortToken);
        control.BeforeWrite(2, static () => throw new IOException("The process died."));

        var death = async () => await _CompleteAsync(dying, first, "first");
        await death.Should().ThrowAsync<IOException>();

        // when - the caller retries once the dead attempt's lease expired, and the first retention passes
        time.Advance(_Lease + TimeSpan.FromSeconds(1));
        var retry = await _AdmitAsync(operations, key);

        if (retry.IsAdmitted)
        {
            await operations.AddTagAsync(retry, tag, AbortToken);
            await _CompleteAsync(operations, retry, "second");
        }

        time.Advance(_Retention * 2);

        // then
        (await operations.GetResultAsync(key, AbortToken)).Should().NotBeNull("its own retention has not passed");
        (await _ScrubAsync(operations, tag)).Should().Be(1, "a kept result stays reachable by its tag");
        (await _ReadResultAsync(operations, key)).Should().Be("scrubbed");
        retry.IsTakeover.Should().BeTrue("the dead attempt never stored a result");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task should_refuse_a_completion_and_keep_the_newer_result_reachable_when_a_takeover_completes_before_its_write(
        int write
    )
    {
        // given - a completion that stalls past its lease before one of its writes, and keeps its result for less time
        var time = new FakeTimeProvider();
        await using var services = _CreateServices(time);
        var (cache, control) = InterleavedCache.Wrap(services.GetRequiredService<ICache>());
        await using var slowServices = _CreateServices(time, cache);
        var slow = slowServices.GetRequiredService<IIdempotentOperations>();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var key = _Key();
        const string tag = "subject:stale-test";

        var first = await _AdmitAsync(slow, key);
        await slow.AddTagAsync(first, tag, AbortToken);
        control.BeforeWrite(write, async () =>
        {
            time.Advance(_Lease + TimeSpan.FromSeconds(1));
            await _CompleteAsync(operations, await _AdmitAsync(operations, key), "second");
        });

        // when
        var complete = async () =>
            await slow.CompleteAsync(first, _Bytes("first"), _Contract, _Retention, cancellationToken: AbortToken);

        // then
        (await complete.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);
        (await _ReadResultAsync(operations, key)).Should().Be("second");

        time.Advance(_Retention * 2);

        (await _ScrubAsync(operations, tag)).Should().Be(1, "the refused completion must not cut the tag entry short");
    }

    [Fact]
    public async Task should_keep_the_tag_entry_when_a_replacement_runs_between_the_writes_of_a_completion()
    {
        // given
        var time = new FakeTimeProvider();
        await using var services = _CreateServices(time);
        var (cache, control) = InterleavedCache.Wrap(services.GetRequiredService<ICache>());
        await using var completingServices = _CreateServices(time, cache);
        var completing = completingServices.GetRequiredService<IIdempotentOperations>();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var key = _Key();
        const string tag = "subject:interleave-test";
        int? replacedBetween = null;

        var admitted = await _AdmitAsync(completing, key);
        await completing.AddTagAsync(admitted, tag, AbortToken);
        control.BeforeWrite(2, async () => replacedBetween = await _ScrubAsync(operations, tag));

        // when
        await _CompleteAsync(completing, admitted, "done");

        // then
        replacedBetween.Should().Be(0, "a replacement skips an operation that has not completed");
        (await _ReadResultAsync(operations, key)).Should().Be("done");

        time.Advance(_Retention * 2);

        (await _ScrubAsync(operations, tag)).Should().Be(1, "the earlier replacement left the tag entry in place");
        (await _ReadResultAsync(operations, key)).Should().Be("scrubbed");
    }

    private static ServiceProvider _CreateServices(FakeTimeProvider? time = null, ICache? sharedCache = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (time is not null)
        {
            services.AddSingleton<TimeProvider>(time);
        }

        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessIdempotency(setup =>
        {
            setup.RegisterExtension(new CacheIdempotencyOptionsExtension(sharedCache: sharedCache));
            setup.ConfigureOptions(static options => options.PurgeInterval = null);
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<IdempotentAdmission> _AdmitAsync(IIdempotentOperations operations, string key)
    {
        return await operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: _Lease,
            retention: _Retention,
            cancellationToken: AbortToken
        );
    }

    private static async Task _CompleteAsync(
        IIdempotentOperations operations,
        IdempotentAdmission admission,
        string result
    )
    {
        // Kept far longer than the admission's retention, so a tag entry this completion did not extend expires first.
        await operations.CompleteAsync(
            admission,
            _Bytes(result),
            _Contract,
            retention: _Retention * 24,
            cancellationToken: AbortToken
        );
    }

    private static async Task<int> _ScrubAsync(IIdempotentOperations operations, string tag)
    {
        return await operations.ReplaceResultsByTagAsync(
            tag,
            _Bytes("scrubbed"),
            _Contract,
            cancellationToken: AbortToken
        );
    }

    private static async Task<string> _ReadResultAsync(IIdempotentOperations operations, string key)
    {
        return Encoding.UTF8.GetString((await operations.GetResultAsync(key, AbortToken))!.Payload.Span);
    }

    private static string _Key()
    {
        return $"key-{Guid.NewGuid():N}";
    }

    private static ReadOnlyMemory<byte> _Bytes(string text)
    {
        return Encoding.UTF8.GetBytes(text);
    }
}
