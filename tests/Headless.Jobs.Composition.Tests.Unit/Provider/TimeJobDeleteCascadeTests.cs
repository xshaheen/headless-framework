// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// Deleting a chain root must take the WHOLE subtree with it. A surviving non-timed descendant is unreachable forever
/// (every claim path requires <c>ScheduledAt != null</c>), and a surviving timed one whose <c>ParentId</c> was nulled
/// passes the <c>ParentId == null</c> arm of the parent-terminal gate and runs unconditionally at its scheduled time.
/// </summary>
public sealed class TimeJobDeleteCascadeTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 08, 02, 12, 00, 00, TimeSpan.Zero);

    /// <summary>
    /// Builds a linear chain <paramref name="depth"/> nodes long: a timed root plus non-timed <c>OnSuccess</c>
    /// descendants. Four levels, because the old implementation hydrated exactly two (children + grandchildren).
    /// </summary>
    private static TimeJobEntity[] _LinearChain(int depth)
    {
        var nodes = new TimeJobEntity[depth];

        for (var level = 0; level < depth; level++)
        {
            var isRoot = level == 0;
            nodes[level] = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = $"fn-{level}",
                Status = JobStatus.Idle,
                ScheduledAt = isRoot ? _Now.AddMinutes(5) : null,
                RunCondition = isRoot ? null : RunCondition.OnSuccess,
                ParentId = isRoot ? null : nodes[level - 1].Id,
            };
        }

        return nodes;
    }

    [Fact]
    public async Task sqlite_remove_time_jobs_async_deletes_every_descendant_level()
    {
        using var database = new SqliteJobsFile();
        await using var services = await _SqliteServicesAsync(database);
        var sut = services.GetRequiredService<IJobPersistenceProvider>();
        var chain = _LinearChain(depth: 4);
        var survivor = _LinearChain(depth: 2);
        await sut.AddTimeJobsAsync(chain, AbortToken);
        await sut.AddTimeJobsAsync(survivor, AbortToken);

        var deleted = await sut.RemoveTimeJobsAsync([chain[0].Id], AbortToken);

        deleted.Should().Be(chain.Length);
        await _AssertRowsDeletedAsync(sut, chain);
        await _AssertRowsRemainAsync(sut, survivor);
    }

    [Fact]
    public async Task sqlite_remove_time_jobs_async_deletes_a_subtree_without_touching_its_ancestors()
    {
        using var database = new SqliteJobsFile();
        await using var services = await _SqliteServicesAsync(database);
        var sut = services.GetRequiredService<IJobPersistenceProvider>();
        var chain = _LinearChain(depth: 4);
        await sut.AddTimeJobsAsync(chain, AbortToken);

        var deleted = await sut.RemoveTimeJobsAsync([chain[2].Id], AbortToken);

        deleted.Should().Be(2);
        await _AssertRowsDeletedAsync(sut, chain[2..]);
        await _AssertRowsRemainAsync(sut, chain[..2]);
    }

    [Fact]
    public async Task in_memory_remove_time_jobs_async_deletes_every_descendant_level()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
        await using var serviceProvider = services.BuildServiceProvider();
        var sut = new JobsInMemoryPersistenceProvider(serviceProvider);
        var chain = _LinearChain(depth: 4);
        var survivor = _LinearChain(depth: 2);
        await sut.AddTimeJobsAsync(chain, AbortToken);
        await sut.AddTimeJobsAsync(survivor, AbortToken);

        var deleted = await sut.RemoveTimeJobsAsync([chain[0].Id], AbortToken);

        deleted.Should().Be(chain.Length);
        await _AssertRowsDeletedAsync(sut, chain);
        await _AssertRowsRemainAsync(sut, survivor);
    }

    private static async Task<ServiceProvider> _SqliteServicesAsync(SqliteJobsFile database)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Substitute.For<INodeMembership>())
            .AddHeadlessJobs(jobs => jobs.DisableBackgroundServices().UseSqlite(database.ConnectionString))
            .BuildServiceProvider();
        await SqliteJobsFile.ApplySchemaAsync(services, AbortToken);

        return services;
    }

    private static async Task _AssertRowsRemainAsync(IJobPersistenceProvider sut, IEnumerable<TimeJobEntity> jobs)
    {
        foreach (var job in jobs)
        {
            (await sut.GetTimeJobByIdAsync(job.Id, AbortToken)).Should().NotBeNull();
        }
    }

    private static async Task _AssertRowsDeletedAsync(IJobPersistenceProvider sut, IEnumerable<TimeJobEntity> jobs)
    {
        foreach (var job in jobs)
        {
            (await sut.GetTimeJobByIdAsync(job.Id, AbortToken)).Should().BeNull();
        }
    }
}
