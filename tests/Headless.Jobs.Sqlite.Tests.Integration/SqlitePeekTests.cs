// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>Runs the peek conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqlitePeekTests(SqliteJobsCoordinationFixture fixture)
    : JobsPeekConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
    private static readonly JobOptions _NoRetries = new() { Retries = 0 };

    /// <summary>
    /// SQLite runs in this process, so a workflow deadline passes on the registered time provider, however far that is
    /// from the wall clock SQLite itself reads. A provider a day ahead must treat a deadline it has passed as ended, and
    /// one a day behind must keep a workflow that still has time, on every path that claims or peeks.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task every_claim_path_ends_a_workflow_deadline_on_the_registered_clock(int skewDays)
    {
        var ct = AbortToken;
        var clock = await Fixture.CreateSkewedNodeClockAsync(TimeSpan.FromDays(skewDays), ct);
        await using var host = await Fixture.StartHostAsync(
            "deadline-clock",
            timeProvider: clock,
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            cancellationToken: ct
        );

        var (openId, expiredId) = await SeedAsync("due");
        await SetScheduledAtOnStoreClockAsync([openId, expiredId], offsetSeconds: 2, ct);
        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);
        await SetScheduledAtOnStoreClockAsync([openId, expiredId], offsetSeconds: -60, ct);
        var due = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        var (immediateOpenId, immediateExpiredId) = await SeedAsync("immediate");
        await SetScheduledAtOnStoreClockAsync([immediateOpenId, immediateExpiredId], offsetSeconds: -1, ct);
        var immediate = await host.Persistence.AcquireImmediateTimeJobsAsync([immediateOpenId, immediateExpiredId], ct);

        peek.Jobs.Select(x => x.Id).Should().Equal(openId);
        due.Select(x => x.Id).Should().Equal(openId);
        immediate.Select(x => x.Id).Should().Equal(immediateOpenId);
        // The lease walk under a claimed root applies the same deadline to the descendants it takes.
        due[0].Children.Should().ContainSingle();
        immediate[0].Children.Should().ContainSingle();

        async Task<(Guid Open, Guid Expired)> SeedAsync(string name)
        {
            var open = await EnqueueAsync(name + "-open");
            var expired = await EnqueueAsync(name + "-expired");
            await SetWorkflowDeadlineAsync(host, open, clock.GetUtcNow().AddMinutes(5), ct);
            await SetWorkflowDeadlineAsync(host, expired, clock.GetUtcNow().AddSeconds(-1), ct);

            return (open, expired);
        }

        Task<Guid> EnqueueAsync(string name)
        {
            var workflow = JobWorkflow
                .Named(name)
                .Deadline(TimeSpan.FromHours(1))
                .Start(new CompStepArgs(name, "s1", "ok"), _NoRetries);
            workflow.Root.Then(new CompStepArgs(name, "s2", "ok"), _NoRetries);

            return host.Scheduler.EnqueueAsync(workflow.Build(), ct);
        }
    }
}
