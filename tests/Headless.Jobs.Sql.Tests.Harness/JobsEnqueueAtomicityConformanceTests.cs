// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-provider conformance for atomic job enqueue via commit coordination (separate from the distributed-lock
/// coordination suite in <c>JobsCoordinationConformanceTests</c>). Proves the coordinated-write seam and the
/// manager routing hold identically on every relational backend:
/// <list type="bullet">
/// <item>A domain write + <c>AddAsync</c> in one enlisted transaction commit together.</item>
/// <item>Rollback — they discard together; the AsyncLocal-capture regression net (a stranded capture would
/// take the direct path and auto-commit the row, leaving it after the coordinated rollback).</item>
/// <item>Two enqueues in one scope both commit.</item>
/// <item>No coordinator → <c>AddAsync</c> inserts directly.</item>
/// <item><c>AddBatchAsync</c> commits / rolls back atomically with the caller's transaction.</item>
/// <item>Cron <c>AddAsync</c> commits / rolls back atomically.</item>
/// <item><c>IJobScheduler</c> preserves enlisted writes and deferred scheduler wake-ups.</item>
/// <item>Capstone — domain write + outbox publish + job enqueue commit or roll back as one unit.</item>
/// </list>
/// Each leaf derives a sealed class with <c>[Collection&lt;TFixture&gt;]</c> and re-declares the methods with
/// <c>[Fact]</c> so the runner discovers them per provider.
/// <para>
/// The fail-loud modes (dead-transaction throw; non-relational fallback) are intentionally <b>not</b> covered
/// here: a real relational enlist always captures a non-null transaction and always exposes
/// <c>IRelationalUnitOfWorkResource</c>, so neither state can arise through the production manager. Reproducing them
/// would require injecting a fake relational context into a real host, which just relocates the unit test with no
/// added fidelity — so they stay unit-only in <c>JobsManagerCoordinatedRoutingTests</c>
/// (<c>TimeJob_dead_transaction_throws_and_persists_nothing</c>,
/// <c>TimeJob_coordinator_without_relational_capability_takes_direct_path</c>,
/// <c>TimeJob_relational_coordinator_but_non_coordinated_provider_throws_mis_wire</c>).
/// </para>
/// </summary>
public abstract class JobsEnqueueAtomicityConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    private sealed record CapstoneMessage(Guid JobId);

    protected async Task VerifyDomainMessageAndJobCommitOrRollBackAtomicallyAsync(bool commit)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "node-a",
            createProbeTable: true,
            includeMessaging: true,
            cancellationToken: ct
        );
        var job = _TimeJob();

        await _RunOrRollbackAsync(
            host.Services,
            commit,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                // The enlisted surface: an IBus publish would write a standalone row that survives the
                // rollback this test forces, which is exactly the non-atomic outcome it guards against.
                await unitOfWork.Outbox.PublishAsync(
                    CommittedTopic.FromRuntimeName<CapstoneMessage>("CapstoneMessage"),
                    new CapstoneMessage(job.Id),
                    innerCt
                );
                await unitOfWork.TimeJobs.AddAsync(job, innerCt);
            },
            ct
        );

        var expected = commit ? 1 : 0;
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(expected);
        (await fixture.CountPublishedMessagesAsync(host.Services, ct)).Should().Be(expected);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(expected);
    }

    [Fact]
    public virtual async Task domain_write_and_enqueue_commit_atomically()
    {
        var ct = AbortToken;
        var sideEffectsProbe = new JobsSideEffectsProbe();
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "node-a",
            createProbeTable: true,
            sideEffectsProbe: sideEffectsProbe,
            cancellationToken: ct
        );
        var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "facade commit");
        var options = new Headless.Jobs.JobOptions
        {
            Description = "facade coordinated enqueue",
            Retries = 3,
            RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(8)],
            OnNodeDeath = NodeDeathPolicy.MarkFailed,
        };
        var scheduledId = Guid.Empty;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                (await unitOfWork.TimeJobs.AddAsync(_TimeJob(), innerCt)).Should().NotBeNull();
                scheduledId = await unitOfWork.Jobs.EnqueueAsync(request, options, innerCt);

                scheduledId.Should().NotBeEmpty();
                sideEffectsProbe.RestartCount.Should().Be(0, "scheduler wake-up must wait for commit");
                sideEffectsProbe.NotificationIds.Should().BeEmpty("notifications must wait for commit");
            },
            ct
        );

        (await fixture.CountTimeJobsAsync(ct)).Should().Be(2);
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
        await sideEffectsProbe.WaitForPostCommitSignalsAsync(restarts: 2, notifications: 2, ct);
        sideEffectsProbe.RestartCount.Should().Be(2);
        sideEffectsProbe.NotificationIds.Should().HaveCount(2).And.Contain(scheduledId);

        var persisted = await host.Persistence.GetTimeJobByIdAsync(scheduledId, ct);
        persisted.Should().NotBeNull();
        persisted!.Function.Should().Be(JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName);
        persisted.Request.Should().NotBeNull();
        JobsHelper
            .ReadJobRequest<CoordinatedFacadeRequest>(
                persisted.Request!,
                host.Services.GetRequiredService<JobsRequestSerializationOptions>()
            )
            .Should()
            .Be(request);
        persisted.Description.Should().Be(options.Description);
        persisted.Retries.Should().Be(options.Retries);
        persisted.RetryDelays.Should().Equal(options.RetryDelays!);
        persisted.OnNodeDeath.Should().Be(options.OnNodeDeath);
    }

    [Fact]
    public virtual async Task rehearsed_block_leaves_one_job_and_wakes_the_scheduler_once()
    {
        // given a host that rehearses, as an application does in Test
        var ct = AbortToken;
        var sideEffectsProbe = new JobsSideEffectsProbe();
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "node-a",
            sideEffectsProbe: sideEffectsProbe,
            // The test projects turn the rehearsal off for the whole process.
            configureServices: static services =>
                services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true),
            cancellationToken: ct
        );
        List<Guid> scheduledIds = [];

        // when
        await fixture.RunReplayableUnitAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            async (unit, innerCt) =>
            {
                var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "rehearsed");
                scheduledIds.Add(await unit.Jobs.EnqueueAsync(request, cancellationToken: innerCt));
            },
            ct
        );

        // then the pass that rolled back left no job, and only the committed pass signalled. The worker delivers
        // signals in order, so one from the first pass would have arrived before the one the test waits for.
        scheduledIds.Should().HaveCount(2);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(scheduledIds[1], ct)).Should().NotBeNull();
        await sideEffectsProbe.WaitForPostCommitSignalsAsync(restarts: 1, notifications: 1, ct);
        sideEffectsProbe.RestartCount.Should().Be(1);
        sideEffectsProbe.NotificationIds.Should().Equal(scheduledIds[1]);
    }

    [Fact]
    public virtual async Task rollback_discards_enqueue_and_domain_write()
    {
        var ct = AbortToken;
        var sideEffectsProbe = new JobsSideEffectsProbe();
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "node-a",
            createProbeTable: true,
            sideEffectsProbe: sideEffectsProbe,
            cancellationToken: ct
        );

        await _RunOrRollbackAsync(
            host.Services,
            commit: false,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                await unitOfWork.TimeJobs.AddAsync(_TimeJob(), innerCt);
                (
                    await unitOfWork.Jobs.EnqueueAsync(
                        new CoordinatedFacadeRequest(Guid.NewGuid(), "facade rollback"),
                        cancellationToken: innerCt
                    )
                )
                    .Should()
                    .NotBeEmpty();
                sideEffectsProbe.RestartCount.Should().Be(0, "scheduler wake-up must wait for commit");
                sideEffectsProbe.NotificationIds.Should().BeEmpty("notifications must wait for commit");
            },
            ct
        );

        // The regression net: a stranded AsyncLocal capture would have direct-inserted (own connection, committed)
        // and left the row behind. Both writes must be gone.
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(0);
        sideEffectsProbe.RestartCount.Should().Be(0);
        sideEffectsProbe.NotificationIds.Should().BeEmpty();
    }

    // Two independent AddAsync calls co-commit atomically (count == 2). Cross-call ordering is caller-determined, not
    // a guarantee of this seam; insertion order within one write is asserted at the unit level on the seam array.
    [Fact]
    public virtual async Task two_enqueues_in_one_scope_both_commit()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("node-a", cancellationToken: ct);

        var first = _TimeJob();
        var second = _TimeJob();

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) =>
            {
                var manager = unitOfWork.TimeJobs;
                (await manager.AddAsync(first, innerCt)).Should().NotBeNull();
                (await manager.AddAsync(second, innerCt)).Should().NotBeNull();
            },
            ct
        );

        // Names every stored row, so a third one shows which function and test left it.
        await using var db = JobsTestDb.For(host.Services);
        var stored = await db.Set<TimeJobEntity>().ToListAsync(ct);
        stored
            .Select(x => $"{x.Id} {x.Function}")
            .Should()
            .BeEquivalentTo($"{first.Id} {first.Function}", $"{second.Id} {second.Function}");
    }

    // A batched AddBatchAsync writes every row inside the caller's transaction and commits or rolls back as one unit.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task batch_enqueue_commits_or_rolls_back_atomically(bool commit)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("node-a", cancellationToken: ct);

        await _RunOrRollbackAsync(
            host.Services,
            commit,
            async (_, unitOfWork, _, _, innerCt) =>
                (await unitOfWork.TimeJobs.AddBatchAsync([_TimeJob(), _TimeJob()], innerCt)).Should().HaveCount(2),
            ct
        );

        (await fixture.CountTimeJobsAsync(ct)).Should().Be(commit ? 2 : 0);
    }

    [Fact]
    public virtual async Task enqueue_without_coordinator_inserts_directly()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("node-a", cancellationToken: ct);

        // No ambient coordinated scope: AddAsync takes the direct path and the row is immediately visible.
        (await host.TimeJobs.AddAsync(_TimeJob(), ct)).Should().NotBeNull();
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public virtual async Task cron_enqueue_commits_or_rolls_back_atomically(bool batch, bool commit)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("node-a", cancellationToken: ct);
        var before = await fixture.CountCronJobsAsync(ct);

        await _RunOrRollbackAsync(
            host.Services,
            commit,
            async (_, unitOfWork, _, _, innerCt) =>
            {
                var manager = unitOfWork.CronJobs;
                if (batch)
                {
                    await manager.AddBatchAsync([_CronJob(), _CronJob()], innerCt);
                }
                else
                {
                    (await manager.AddAsync(_CronJob(), innerCt)).Should().NotBeNull();
                }
            },
            ct
        );

        (await fixture.CountCronJobsAsync(ct)).Should().Be(commit ? before + 1 : before);
    }

    private async Task _RunOrRollbackAsync(
        IServiceProvider services,
        bool commit,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        if (commit)
        {
            await fixture.RunCoordinatedTransactionAsync(services, operation, cancellationToken);
            return;
        }

        var sentinel = new InvalidOperationException("force rollback");
        var act = () =>
            fixture.RunCoordinatedTransactionAsync(
                services,
                async (sp, uow, conn, tx, innerCt) =>
                {
                    await operation(sp, uow, conn, tx, innerCt);
                    throw sentinel;
                },
                cancellationToken
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
    }

    private static TimeJobEntity _TimeJob() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Description = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
            // Far-future so the deferred immediate-dispatch branch never runs — keeps the assertion on row presence.
            ScheduledAt = FixedInstants.FarFuture,
        };

    private static CronJobEntity _CronJob() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Description = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            // CronScheduleCache parses with IncludingSeconds = true, so the expression has six fields.
            Expression = "0 0 0 * * *",
            Request = [],
        };
}

/// <summary>
/// The atomicity facts that need messaging storage, which only server backends provide.
/// </summary>
public abstract class JobsServerEnqueueAtomicityConformanceTests<TFixture>(TFixture fixture)
    : JobsEnqueueAtomicityConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual Task domain_message_and_job_commit_or_roll_back_atomically(bool commit) =>
        VerifyDomainMessageAndJobCommitOrRollBackAtomicallyAsync(commit);
}
