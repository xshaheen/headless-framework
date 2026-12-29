// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class JobsKeyedSchedulingConformanceTests<TFixture>
{
    [Fact]
    public virtual async Task keyed_schedule_replace_and_cancel_persist_each_generation()
    {
        await using var host = await _CreateRetryHostAsync(new JobsCommandInterceptor());
        var key = new JobKey("native-retry");
        var created = await host.Persistence.ScheduleKeyedTimeJobAsync(
            key,
            JobsKeyedSchedulingScenarios.Candidate(),
            cancellationToken: AbortToken
        );
        created.Disposition.Should().Be(JobScheduleDisposition.Created);
        var replaced = await host.Persistence.ScheduleKeyedTimeJobAsync(
            key,
            JobsKeyedSchedulingScenarios.Candidate([4]),
            1,
            AbortToken
        );
        replaced.Disposition.Should().Be(JobScheduleDisposition.Replaced);
        replaced.Generation.Should().Be(2);
        var cancelled = await host.Persistence.CancelKeyedTimeJobAsync(new JobKeyScope("deadline"), key, 2, AbortToken);
        cancelled.Disposition.Should().Be(JobScheduleDisposition.Cancelled);
        var persisted = await host.Persistence.GetTimeJobByIdAsync(replaced.RunId!.Value, AbortToken);
        persisted!.Status.Should().Be(JobStatus.Cancelled);
        persisted.Generation.Should().Be(2);
        persisted.Request.Should().Equal(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task keyed_retry_restores_candidate_properties(bool replace)
    {
        var fault = new FirstInsertFault();
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var key = new JobKey("retry-candidate");
        if (replace)
        {
            await store.ScheduleKeyedTimeJobAsync(key, _RetryCandidate(), cancellationToken: AbortToken);
        }

        var candidate = _RetryCandidate();
        fault.Armed = true;
        var result = await store.ScheduleKeyedTimeJobAsync(key, candidate, replace ? 1 : null, AbortToken);

        result.Disposition.Should().Be(replace ? JobScheduleDisposition.Replaced : JobScheduleDisposition.Created);
        result.Generation.Should().Be(replace ? 2 : 1);
        result.RunId.Should().Be(candidate.Id);
        fault.Inserts.Should().Be(2, "the failed attempt's insert is sent again");
        candidate.BusinessKey.Should().Be(key.Value);
        candidate.Generation.Should().Be(result.Generation);
        candidate.Request.Should().Equal(1, 2, 3);
        candidate.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        candidate.Description.Should().Be("consumer-value");

        await using var context = await _CreateRetryContextAsync(host);
        var stored = await context.Set<TimeJobEntity>().SingleAsync(row => row.Id == result.RunId, AbortToken);
        stored.Request.Should().Equal(1, 2, 3);
        stored.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        stored.Description.Should().Be("consumer-value");
        stored.IntentFingerprint.Should().Be(candidate.IntentFingerprint);
        (await context.Set<TimeJobEntity>().CountAsync(AbortToken)).Should().Be(replace ? 2 : 1);
        (await context.Set<TimeJobEntity>().CountAsync(row => row.IsCurrentGeneration == true, AbortToken))
            .Should()
            .Be(1);
    }

    [Theory]
    [InlineData("schedule", false)]
    [InlineData("schedule", true)]
    [InlineData("replace", false)]
    [InlineData("replace", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    public virtual async Task keyed_commit_fault_is_not_replayed(string operation, bool afterCommit)
    {
        var fault = new JobsCommitFault(afterCommit);
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var key = new JobKey("commit-fault");
        if (operation is not "schedule")
        {
            await store.ScheduleKeyedTimeJobAsync(key, _RetryCandidate(), cancellationToken: AbortToken);
        }

        var candidate = _RetryCandidate();
        await Fixture.ArmCommitFaultAsync(fault, AbortToken);
        Func<Task<JobScheduleResult>> execute = operation switch
        {
            "schedule" => () => store.ScheduleKeyedTimeJobAsync(key, candidate, cancellationToken: AbortToken),
            "replace" => () => store.ScheduleKeyedTimeJobAsync(key, candidate, 1, AbortToken),
            "cancel" => () => store.CancelKeyedTimeJobAsync(new JobKeyScope(candidate.Function), key, 1, AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        await execute.Should().ThrowAsync<DbException>();
        (await Fixture.DisarmCommitFaultAsync(fault, AbortToken)).Should().Be(1);
        candidate.BusinessKey.Should().BeNull();
        candidate.Generation.Should().BeNull();

        await using var context = await _CreateRetryContextAsync(host);
        var rows = await context.Set<TimeJobEntity>().ToListAsync(AbortToken);
        var originalRows = operation is "schedule" ? 0 : 1;
        var insertedRows = afterCommit && operation is not "cancel" ? 1 : 0;
        rows.Should().HaveCount(originalRows + insertedRows);
        if (rows.Count != 0)
        {
            var current = rows.Single(row => row.IsCurrentGeneration == true);
            current.Generation.Should().Be(afterCommit && operation is "replace" ? 2 : 1);
            current.Status.Should().Be(afterCommit && operation is "cancel" ? JobStatus.Cancelled : JobStatus.Idle);
        }
    }

    [Theory]
    [InlineData("chain", false)]
    [InlineData("chain", true)]
    [InlineData("cron", false)]
    [InlineData("cron", true)]
    [InlineData("seeded-cron", false)]
    [InlineData("seeded-cron", true)]
    [InlineData("workflow", false)]
    [InlineData("workflow", true)]
    public virtual async Task ordinary_insert_commit_fault_is_not_replayed(string shape, bool afterCommit)
    {
        // given
        var fault = new JobsCommitFault(afterCommit);
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var root = _RetryCandidate();
        var other = _RetryCandidate();
        if (shape is "chain")
        {
            root.Children.Add(other);
        }

        await Fixture.ArmCommitFaultAsync(fault, AbortToken);
        Task insertAsync() =>
            shape switch
            {
                "roots" => store.AddTimeJobsAsync([root, other], AbortToken),
                "chain" => store.AddTimeJobsAsync([root], AbortToken),
                "seeded-roots" => store.AddTimeJobsAsync(
                    [root, other],
                    static (_, storeNow) => storeNow.AddHours(1),
                    AbortToken
                ),
                "cron" => store.InsertCronJobsAsync([_CronCandidate(), _CronCandidate()], AbortToken),
                "seeded-cron" => store.InsertCronJobsAsync(
                    [_CronCandidate(), _CronCandidate()],
                    static (_, storeNow) => _PositionSeed(storeNow),
                    AbortToken
                ),
                "workflow" => _AddWorkflowAsync(store, root),
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            };

        // when: the caller sees the commit's own fault, never a duplicate key raised by a replay of stored rows
        await FluentActions.Awaiting(insertAsync).Should().ThrowAsync<DbException>();

        // then
        (await Fixture.DisarmCommitFaultAsync(fault, AbortToken)).Should().Be(1);
        await using var context = await _CreateRetryContextAsync(host);
        var stored = shape is "cron" or "seeded-cron"
            ? await context.Set<CronJobEntity>().CountAsync(AbortToken)
            : await context.Set<TimeJobEntity>().CountAsync(AbortToken);
        stored.Should().Be(afterCommit ? 2 : 0);
    }

    [Fact]
    public virtual async Task ordinary_chain_insert_replays_a_fault_raised_before_the_commit()
    {
        // given
        var fault = new FirstInsertFault();
        await using var host = await _CreateRetryHostAsync(fault);
        var root = _RetryCandidate();
        var child = _RetryCandidate();
        root.Children.Add(child);
        fault.Armed = true;

        // when
        var inserted = await _RetryStore(host).AddTimeJobsAsync([root], AbortToken);

        // then
        inserted.Should().Be(2);
        fault.Inserts.Should().BeGreaterThan(1, "the failed attempt's insert is sent again");
        await using var context = await _CreateRetryContextAsync(host);
        var stored = await context.Set<TimeJobEntity>().ToListAsync(AbortToken);
        stored.Should().HaveCount(2);
        stored.Single(row => row.Id == child.Id).ParentId.Should().Be(root.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task idempotent_chain_insert_replays_fault_without_corrupting_children(bool preAssignedRootId)
    {
        var saves = new ArmedSaves();
        var fault = _FailFirstArmedSave(saves);
        await using var host = await _CreateRetryHostAsync(fault);
        var root = _RetryCandidate();
        if (!preAssignedRootId)
        {
            root.Id = Guid.Empty;
        }

        root.ScheduledAt = null;
        var child = _RetryCandidate();
        child.RunCondition = RunCondition.OnSuccess;
        child.ScheduledAt = null;
        root.Children.Add(child);
        saves.Armed = true;

        var result = await _RetryStore(host)
            .AddIdempotentTimeJobAsync(
                root,
                $"idem-chain-retry-{preAssignedRootId}",
                TimeSpan.FromMinutes(10),
                static (_, storeNow) => storeNow.AddHours(1),
                AbortToken
            );

        result.Created.Should().BeTrue();
        result.JobId.Should().Be(root.Id);
        root.Id.Should().NotBeEmpty();
        root.ScheduledAt.Should().NotBeNull();
        child.ScheduledAt.Should().NotBeNull();
        child.Parent.Should().BeNull("caller children must not retain a reference to an internal attempt clone");
        saves.Contexts.Should().HaveCount(2, "each attempt inserts through its own context");

        await using var context = await _CreateRetryContextAsync(host);
        var stored = await context.Set<TimeJobEntity>().ToListAsync(AbortToken);
        stored.Should().HaveCount(2, "retry must not insert a phantom duplicate root");
        stored.Single(row => row.Id == child.Id).ParentId.Should().Be(root.Id);
    }

    [Theory]
    [InlineData("roots")]
    [InlineData("seeded-roots")]
    public virtual async Task a_single_statement_insert_with_a_lost_reply_is_not_replayed(string shape)
    {
        // given: the statement commits on its own, so a fault that is not a reported rollback leaves it unknown
        var fault = new FirstInsertFault();
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var root = _RetryCandidate();
        var other = _RetryCandidate();
        fault.Armed = true;

        // when
        Func<Task> insert = shape is "roots"
            ? () => (Task)store.AddTimeJobsAsync([root, other], AbortToken)
            : () =>
                (Task)store.AddTimeJobsAsync([root, other], static (_, storeNow) => storeNow.AddHours(1), AbortToken);
        await insert.Should().ThrowAsync<DbException>();

        // then
        fault.Inserts.Should().Be(1);
        await using var context = await _CreateRetryContextAsync(host);
        (await context.Set<TimeJobEntity>().CountAsync(AbortToken)).Should().Be(0);
    }

    [Theory]
    [InlineData("roots")]
    [InlineData("chain")]
    [InlineData("seeded-roots")]
    [InlineData("cron")]
    [InlineData("seeded-cron")]
    [InlineData("workflow")]
    public virtual async Task ordinary_insert_replay_starts_from_the_callers_values(string shape)
    {
        // given
        // Root rows alone go in as one statement with no transaction, so only a rollback the server reports proves
        // that a second send cannot store them twice.
        var fault = new FirstInsertFault(shape is "roots" or "seeded-roots" ? Fixture.CreateDeadlockFailure : null);
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var root = _RetryCandidate();
        var other = _RetryCandidate();
        var cron = _CronCandidate();
        cron.Request = [1, 2, 3];
        var dueTimesSeen = new List<DateTimeOffset?>();
        var positionsSeen = new List<DateTimeOffset>();
        if (shape is "chain")
        {
            root.Children.Add(other);
        }
        else if (shape is "seeded-roots")
        {
            // No due time means run now: a replay that sees the failed attempt's seed would take it for the caller's.
            root.ScheduledAt = null;
        }

        fault.Armed = true;

        // when
        await (
            shape switch
            {
                "roots" => store.AddTimeJobsAsync([root, other], AbortToken),
                "chain" => store.AddTimeJobsAsync([root], AbortToken),
                "seeded-roots" => (Task)
                    store.AddTimeJobsAsync(
                        [root],
                        (job, storeNow) =>
                        {
                            dueTimesSeen.Add(((TimeJobEntity)job).ScheduledAt);
                            return storeNow;
                        },
                        AbortToken
                    ),
                "cron" => store.InsertCronJobsAsync([cron], AbortToken),
                "seeded-cron" => store.InsertCronJobsAsync(
                    [cron],
                    (job, storeNow) =>
                    {
                        positionsSeen.Add(job.ReconciledThrough);
                        return _PositionSeed(storeNow);
                    },
                    AbortToken
                ),
                "workflow" => _AddWorkflowAsync(store, root),
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            }
        );

        // then
        fault.Inserts.Should().BeGreaterThan(1, "the failed attempt's insert is sent again");
        await using var context = await _CreateRetryContextAsync(host);
        var storedJobs = await context.Set<TimeJobEntity>().ToListAsync(AbortToken);
        var storedCrons = await context.Set<CronJobEntity>().ToListAsync(AbortToken);
        storedJobs
            .Should()
            .HaveCount(
                shape is "roots" or "chain" or "workflow" ? 2
                : shape is "seeded-roots" ? 1
                : 0
            );
        storedJobs.Should().AllSatisfy(row => row.Request.Should().Equal(1, 2, 3));
        storedJobs.Should().AllSatisfy(row => row.Description.Should().Be("consumer-value"));
        var storedWorkflows = await context.Set<JobWorkflowInstanceEntity>().ToListAsync(AbortToken);
        storedWorkflows.Should().HaveCount(shape is "workflow" ? 1 : 0);
        storedWorkflows.Should().AllSatisfy(row => row.Name.Should().Be("retry-workflow"));
        storedCrons.Should().HaveCount(shape is "cron" or "seeded-cron" ? 1 : 0);
        storedCrons.Should().AllSatisfy(row => row.Request.Should().Equal(1, 2, 3));
        if (shape is "seeded-roots")
        {
            dueTimesSeen.Should().HaveCount(2).And.OnlyContain(dueTime => dueTime == null);
        }
        else if (shape is "seeded-cron")
        {
            positionsSeen.Should().HaveCount(2).And.OnlyContain(position => position == default);
        }

        // The caller's own entities carry what was stored.
        root.Description.Should().Be("consumer-value");
        root.Request.Should().Equal(1, 2, 3);
        cron.Request.Should().Equal(1, 2, 3);
    }

    private Task<StartedJobsHost> _CreateRetryHostAsync(JobsCommandInterceptor interceptor) =>
        Fixture.StartHostAsync(
            "keyed-retry",
            interceptor: interceptor,
            configureJobs: static jobs =>
                jobs.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<CoordinatedJobsModule>(),
            start: false,
            cancellationToken: AbortToken
        );

    private static IJobPersistenceProvider _RetryStore(StartedJobsHost host) =>
        host.Services.GetRequiredService<IJobPersistenceProvider>();

    private static Task<JobsTestDb> _CreateRetryContextAsync(StartedJobsHost host) =>
        host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(AbortToken);

    private static async Task _SeedRetryRowsAsync(StartedJobsHost host, params object[] rows)
    {
        await using var context = await _CreateRetryContextAsync(host);
        context.AddRange(rows);
        await context.SaveChangesAsync(AbortToken);
    }

    private static TimeJobEntity _RetryCandidate() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "deadline",
            ContractVersion = "1",
            ScheduledAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(7),
            Request = [1, 2, 3],
            RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)],
            Description = "consumer-value",
        };

    private static CronJobEntity _CronCandidate() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "deadline",
            Expression = "0 0 * * * *",
        };

    private static CronSchedulePositionSeed _PositionSeed(DateTimeOffset storeNow) =>
        new() { ReconciledThrough = storeNow, NextDueAt = storeNow.AddHours(1) };

    private static Task<TimeJobDueTimeSeedResult> _AddWorkflowAsync(IJobPersistenceProvider store, TimeJobEntity root)
    {
        root.WorkflowId = root.Id;
        var completion = _RetryCandidate();
        completion.WorkflowId = root.Id;
        completion.Function = JobContract.WorkflowCompletionFunction;

        return store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = root.Id,
                Name = "retry-workflow",
                RootFunction = root.Function,
                Status = JobWorkflowStatus.Running,
            },
            root,
            completion,
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );
    }

    // Fails the first insert of the armed window before it is sent, which the store retries as a transient fault, and
    // counts every insert it was asked to send.
    private sealed class FirstInsertFault(Func<Exception>? createFailure = null) : JobsCommandInterceptor
    {
        private int _inserts;

        public bool Armed { get; set; }

        public int Inserts => Volatile.Read(ref _inserts);

        public override void CommandExecuting(DbCommand command)
        {
            if (
                Armed
                // The SQL Server key lock fills a table variable, which stores no row.
                && command
                    .CommandText.Replace("INSERT INTO @", string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _inserts) == 1
            )
            {
                throw createFailure?.Invoke() ?? new JobsInjectedFault();
            }
        }
    }
}
