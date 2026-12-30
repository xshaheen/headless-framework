// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// A run-now time job is stamped by the store inside its write, from the store's own clock. The in-memory store's clock
/// is its <see cref="TimeProvider"/>.
/// </summary>
public sealed class StoreClockDueTimeProviderTests : TestBase
{
    private const string _Function = "store-clock-fn";

    private static readonly DateTimeOffset _StoreNow = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_stamp_a_run_now_root_from_the_in_memory_store_clock_when_seeded()
    {
        var clock = new FakeTimeProvider(_StoreNow);
        var store = _InMemoryStore(clock);
        var job = _Job(scheduledAt: null);

        var result = await store.AddTimeJobsAsync([job], _RunNow(job.Id), AbortToken);

        result.StoreNow.Should().Be(_StoreNow);
        result.AffectedRows.Should().Be(1);
        (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.ScheduledAt.Should().Be(_StoreNow);
    }

    [Fact]
    public async Task should_stamp_every_run_now_root_of_a_batch_with_one_instant_and_keep_an_absolute_root_when_seeded()
    {
        var clock = new FakeTimeProvider(_StoreNow);
        var store = _InMemoryStore(clock);
        var absoluteTime = _StoreNow.AddHours(3);
        var runNow = new[] { _Job(null), _Job(null), _Job(null) };
        var absolute = _Job(absoluteTime);

        var result = await store.AddTimeJobsAsync(
            [.. runNow, absolute],
            _RunNow([.. runNow.Select(x => x.Id)]),
            AbortToken
        );

        result.AffectedRows.Should().Be(4);
        foreach (var job in runNow)
        {
            (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.ScheduledAt.Should().Be(_StoreNow);
        }

        (await store.GetTimeJobByIdAsync(absolute.Id, AbortToken))!.ScheduledAt.Should().Be(absoluteTime);
    }

    [Fact]
    public async Task should_stamp_an_idempotent_run_now_creation_and_write_nothing_on_a_hit_within_the_window()
    {
        var clock = new FakeTimeProvider(_StoreNow);
        var store = _InMemoryStore(clock);
        var winner = _Job(null);

        var created = await store.AddIdempotentTimeJobAsync(
            winner,
            "key-1",
            TimeSpan.FromMinutes(10),
            _RunNow(winner.Id),
            AbortToken
        );
        clock.Advance(TimeSpan.FromMinutes(1));
        var loser = _Job(null);
        var loserId = loser.Id;
        var hit = await store.AddIdempotentTimeJobAsync(
            loser,
            "key-1",
            TimeSpan.FromMinutes(10),
            _RunNow(loserId),
            AbortToken
        );

        created.Created.Should().BeTrue();
        created.StoreNow.Should().Be(_StoreNow);
        (await store.GetTimeJobByIdAsync(winner.Id, AbortToken))!.ScheduledAt.Should().Be(_StoreNow);
        hit.Created.Should().BeFalse();
        hit.JobId.Should().Be(winner.Id);
        (await store.GetTimeJobByIdAsync(loserId, AbortToken)).Should().BeNull();
    }

    private static TimeJobDueTimeSeeder _RunNow(params Guid[] relativeRootIds)
    {
        return (root, storeNow) => relativeRootIds.Contains(root.Id) ? storeNow : null;
    }

    private static TimeJobEntity _Job(DateTimeOffset? scheduledAt)
    {
        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Request = [],
            ScheduledAt = scheduledAt,
        };
    }

    private static JobsInMemoryPersistenceProvider _InMemoryStore(TimeProvider clock)
    {
        var services = new ServiceCollection()
            .AddSingleton(clock)
            .AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7))
            .BuildServiceProvider();

        return new JobsInMemoryPersistenceProvider(services);
    }
}
