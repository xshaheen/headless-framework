// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Coordination;
using Headless.EntityFramework.Testing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Reliability;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public abstract partial class JobsKeyedSchedulingConformanceTests<TFixture>
{
    protected abstract void ConfigureRetry(DbContextOptionsBuilder options);

    [Fact]
    public virtual async Task keyed_operations_support_retry_enabled_contexts()
    {
        await using var host = await _CreateNativeRetryHostAsync("keyed-native-retry");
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
    public virtual async Task keyed_retry_restores_candidate_and_custom_properties(bool replace)
    {
        var saves = new ArmedSaves();
        var fault = _FailFirstArmedSave(saves, static context =>
        {
            var row = context.ChangeTracker.Entries<RetryTimeJob>().Single().Entity;
            // Mutations after the first durable write must not contaminate the replacement attempt.
            row.Request![0] = 99;
            row.RetryDelays![0] = TimeSpan.FromSeconds(99);
            row.CustomLabel = "failed-attempt";
        });
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var key = new JobKey("retry-candidate");
        if (replace)
        {
            await store.ScheduleKeyedTimeJobAsync(key, _RetryCandidate(), cancellationToken: AbortToken);
        }

        var candidate = _RetryCandidate();
        saves.Armed = true;
        var result = await store.ScheduleKeyedTimeJobAsync(key, candidate, replace ? 1 : null, AbortToken);

        result.Disposition.Should().Be(replace ? JobScheduleDisposition.Replaced : JobScheduleDisposition.Created);
        result.Generation.Should().Be(replace ? 2 : 1);
        result.RunId.Should().Be(candidate.Id);
        fault.MatchedCount.Should().Be(2);
        saves.Contexts.Should().HaveCount(2);
        candidate.BusinessKey.Should().Be(key.Value);
        candidate.Generation.Should().Be(result.Generation);
        candidate.Request.Should().Equal(1, 2, 3);
        candidate.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        candidate.CustomLabel.Should().Be("consumer-value");

        await using var context = await _CreateRetryContextAsync(host);
        var stored = await context.Set<RetryTimeJob>().SingleAsync(row => row.Id == result.RunId, AbortToken);
        stored.Request.Should().Equal(1, 2, 3);
        stored.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        stored.CustomLabel.Should().Be("consumer-value");
        stored.IntentFingerprint.Should().Be(candidate.IntentFingerprint);
        (await context.Set<RetryTimeJob>().CountAsync(AbortToken)).Should().Be(replace ? 2 : 1);
        (await context.Set<RetryTimeJob>().CountAsync(row => row.IsCurrentGeneration == true, AbortToken))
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
        var fault = new KeyedCommitFailureInterceptor(afterCommit);
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var key = new JobKey("commit-fault");
        if (operation is not "schedule")
        {
            await store.ScheduleKeyedTimeJobAsync(key, _RetryCandidate(), cancellationToken: AbortToken);
        }

        var candidate = _RetryCandidate();
        fault.Armed = true;
        Func<Task<JobScheduleResult>> execute = operation switch
        {
            "schedule" => () => store.ScheduleKeyedTimeJobAsync(key, candidate, cancellationToken: AbortToken),
            "replace" => () => store.ScheduleKeyedTimeJobAsync(key, candidate, 1, AbortToken),
            "cancel" => () => store.CancelKeyedTimeJobAsync(new JobKeyScope(candidate.Function), key, 1, AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        await execute.Should().ThrowAsync<KeyedTransientFailureException>();
        fault.Attempts.Should().Be(1);
        candidate.BusinessKey.Should().BeNull();
        candidate.Generation.Should().BeNull();

        await using var context = await _CreateRetryContextAsync(host);
        var rows = await context.Set<RetryTimeJob>().ToListAsync(AbortToken);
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
    [InlineData("roots", false)]
    [InlineData("roots", true)]
    [InlineData("chain", false)]
    [InlineData("chain", true)]
    [InlineData("seeded-roots", false)]
    [InlineData("seeded-roots", true)]
    [InlineData("cron", false)]
    [InlineData("cron", true)]
    [InlineData("seeded-cron", false)]
    [InlineData("seeded-cron", true)]
    [InlineData("workflow", false)]
    [InlineData("workflow", true)]
    public virtual async Task ordinary_insert_commit_fault_is_not_replayed(string shape, bool afterCommit)
    {
        // given
        var fault = new KeyedCommitFailureInterceptor(afterCommit);
        await using var host = await _CreateRetryHostAsync(fault);
        var store = _RetryStore(host);
        var root = _RetryCandidate();
        var other = _RetryCandidate();
        if (shape is "chain")
        {
            root.Children.Add(other);
        }

        fault.Armed = true;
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
        await FluentActions.Awaiting(insertAsync).Should().ThrowAsync<KeyedTransientFailureException>();

        // then
        fault.Attempts.Should().Be(1);
        await using var context = await _CreateRetryContextAsync(host);
        var stored = shape is "cron" or "seeded-cron"
            ? await context.Set<CronJobEntity>().CountAsync(AbortToken)
            : await context.Set<RetryTimeJob>().CountAsync(AbortToken);
        stored.Should().Be(afterCommit ? 2 : 0);
    }

    [Fact]
    public virtual async Task ordinary_chain_insert_replays_a_fault_raised_before_the_commit()
    {
        // given
        var saves = new ArmedSaves();
        var fault = _FailFirstArmedSave(saves);
        await using var host = await _CreateRetryHostAsync(fault);
        var root = _RetryCandidate();
        var child = _RetryCandidate();
        root.Children.Add(child);
        saves.Armed = true;

        // when
        var inserted = await _RetryStore(host).AddTimeJobsAsync([root], AbortToken);

        // then
        inserted.Should().Be(2);
        saves.Contexts.Should().HaveCount(2, "each attempt inserts through its own context");
        await using var context = await _CreateRetryContextAsync(host);
        var stored = await context.Set<RetryTimeJob>().ToListAsync(AbortToken);
        stored.Should().HaveCount(2);
        stored.Single(row => row.Id == child.Id).ParentId.Should().Be(root.Id);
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
        // given: a save interceptor that rewrites what it saves (one that encrypts the request, for example) edits the
        // failed attempt's entities, and those edits must not reach the replacement attempt
        var saves = new ArmedSaves();
        var fault = _FailFirstArmedSave(saves, static context =>
        {
            foreach (var entry in context.ChangeTracker.Entries<RetryTimeJob>())
            {
                entry.Entity.Request![0] = 99;
                entry.Entity.CustomLabel = "failed-attempt";
            }

            foreach (var entry in context.ChangeTracker.Entries<JobWorkflowInstanceEntity>())
            {
                entry.Entity.Name = "failed-attempt";
            }

            foreach (var entry in context.ChangeTracker.Entries<CronJobEntity>())
            {
                entry.Entity.Request = [99];
            }
        });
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

        saves.Armed = true;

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
                            dueTimesSeen.Add(((RetryTimeJob)job).ScheduledAt);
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
        saves.Contexts.Should().HaveCount(2, "each attempt inserts through its own context");
        await using var context = await _CreateRetryContextAsync(host);
        var storedJobs = await context.Set<RetryTimeJob>().ToListAsync(AbortToken);
        var storedCrons = await context.Set<CronJobEntity>().ToListAsync(AbortToken);
        storedJobs
            .Should()
            .HaveCount(
                shape is "roots" or "chain" or "workflow" ? 2
                : shape is "seeded-roots" ? 1
                : 0
            );
        storedJobs.Should().AllSatisfy(row => row.Request.Should().Equal(1, 2, 3));
        storedJobs.Should().AllSatisfy(row => row.CustomLabel.Should().Be("consumer-value"));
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
        root.CustomLabel.Should().Be("consumer-value");
        root.Request.Should().Equal(1, 2, 3);
        cron.Request.Should().Equal(1, 2, 3);
    }

    [Fact]
    public virtual async Task ordinary_insert_replay_restores_the_custom_entities_a_job_reaches()
    {
        // given: a target mapped as a shared-type entity (one CLR type, several tables), which only its navigation can
        // name, an owned type, and a list a converter stores in one column
        var saves = new ArmedSaves();
        var fault = _FailFirstArmedSave(saves, static context =>
        {
            var row = context.ChangeTracker.Entries<RetryTimeJob>().Single().Entity;
            row.Probe!.Label = "failed-attempt";
            row.Contact!.Name = "failed-attempt";
            row.Labels.Add("failed-attempt");
        });
        await using var host = await _CreateRetryHostAsync(fault);
        var job = _RetryCandidate();
        job.Probe = new RetryProbe { Label = "consumer-value" };
        job.Contact = new RetryContact { Name = "consumer-value" };
        job.Labels = ["consumer-value"];
        saves.Armed = true;

        // when
        await _RetryStore(host).AddTimeJobsAsync([job], AbortToken);

        // then
        saves.Contexts.Should().HaveCount(2, "each attempt inserts through its own context");
        await using var context = await _CreateRetryContextAsync(host);
        var stored = await context.Set<RetryTimeJob>().Include(row => row.Probe).SingleAsync(AbortToken);
        stored.Probe.Should().NotBeNull("the replay still links the job to the entity it reaches");
        stored.Probe!.Label.Should().Be("consumer-value");
        stored.Contact!.Name.Should().Be("consumer-value");
        stored.Labels.Should().Equal("consumer-value");
    }

    private Task<StartedJobsHost> _CreateNativeRetryHostAsync(string nodeId) =>
        _CreateSchemaHostAsync<JobsDbContext>(() =>
            Fixture.BuildCoordinatedEnqueueHost<JobsDbContext>(nodeId, ConfigureRetry)
        );

    private Task<StartedJobsHost> _CreateRetryHostAsync(IInterceptor interceptor) =>
        _CreateSchemaHostAsync<RetryJobsDbContext>(() => _BuildRetryHost(interceptor));

    private async Task<StartedJobsHost> _CreateSchemaHostAsync<TContext>(Func<IHost> buildHost)
        where TContext : DbContext
    {
        await Fixture.ResetDatabaseAsync(AbortToken);
        var handle = new StartedJobsHost(buildHost(), started: false);
        try
        {
            await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<TContext>(handle.Host, AbortToken);
            return handle;
        }
        catch
        {
            await handle.DisposeAsync();
            throw;
        }
    }

    private static IJobPersistenceProvider<RetryTimeJob, CronJobEntity> _RetryStore(StartedJobsHost host) =>
        host.Services.GetRequiredService<IJobPersistenceProvider<RetryTimeJob, CronJobEntity>>();

    private static Task<RetryJobsDbContext> _CreateRetryContextAsync(StartedJobsHost host) =>
        host.Services.GetRequiredService<IDbContextFactory<RetryJobsDbContext>>().CreateDbContextAsync(AbortToken);

    private static async Task _SeedRetryRowsAsync(StartedJobsHost host, params object[] rows)
    {
        await using var context = await _CreateRetryContextAsync(host);
        context.AddRange(rows);
        await context.SaveChangesAsync(AbortToken);
    }

    private IHost _BuildRetryHost(IInterceptor interceptor)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddHeadlessCoordination(Fixture.ConfigureCoordination);
        builder.Services.AddHeadlessJobs<RetryTimeJob, CronJobEntity>(options =>
        {
            options.DisableBackgroundServices();
            options.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<CoordinatedJobsModule>();
            options.UseEntityFramework(ef =>
                ef.UsePortableClaims(Fixture.Dialect)
                    .UseJobsDbContext<RetryJobsDbContext>(db =>
                    {
                        Fixture.ConfigureStore(db);
                        db.ReplaceService<IExecutionStrategyFactory, KeyedRetryStrategyFactory>()
                            .AddInterceptors(interceptor);
                    })
            );
        });
        builder.Services.AddDeployStepsOnStartup();
        return builder.Build();
    }

    private static RetryTimeJob _RetryCandidate() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "deadline",
            ContractVersion = "1",
            ScheduledAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(7),
            Request = [1, 2, 3],
            RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)],
            CustomLabel = "consumer-value",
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

    private static Task<TimeJobDueTimeSeedResult> _AddWorkflowAsync(
        IJobPersistenceProvider<RetryTimeJob, CronJobEntity> store,
        RetryTimeJob root
    )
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

    private sealed class RetryTimeJob : TimeJobEntity<RetryTimeJob>
    {
        public string CustomLabel { get; set; } = "";

        public List<string> Labels { get; set; } = [];

        public RetryContact? Contact { get; set; }

        public RetryProbe? Probe { get; set; }
    }

    private sealed class RetryContact
    {
        public required string Name { get; set; }
    }

    private sealed class RetryProbe
    {
        public Guid Id { get; set; }

        public required string Label { get; set; }
    }

    private sealed class RetryJobsDbContext(DbContextOptions<RetryJobsDbContext> options)
        : JobsDbContext<RetryTimeJob, CronJobEntity>(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            const string probe = "RetryProbe";
            // Before the base call, or the model would first discover the type as an ordinary entity.
            modelBuilder
                .SharedTypeEntity<RetryProbe>(probe)
                // The table name the fixtures already drop after the job table.
                .ToTable("ApplicationProbe", HeadlessStorageDefaults.Schema);
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<RetryTimeJob>(job =>
            {
                job.OwnsOne(row => row.Contact);
                job.HasOne(probe, nameof(RetryTimeJob.Probe)).WithMany().HasForeignKey("ProbeId");
            });
        }
    }

    public sealed class KeyedTransientFailureException : Exception;

    private sealed class KeyedRetryStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is KeyedTransientFailureException;
    }

    private sealed class KeyedRetryStrategyFactory(ExecutionStrategyDependencies dependencies)
        : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new KeyedRetryStrategy(dependencies);
    }

    // Fails the first armed save after its SQL already ran inside the transaction, so the retry has to undo the whole
    // attempt. corruptFirstAttempt edits the failed attempt's tracked entities just before the fault surfaces.
    private static SaveChangesFailureInterceptor _FailFirstArmedSave(
        ArmedSaves saves,
        Action<DbContext>? corruptFirstAttempt = null
    )
    {
        return new SaveChangesFailureInterceptor(
            context =>
            {
                corruptFirstAttempt?.Invoke(context);
                return new KeyedTransientFailureException();
            },
            saves.Observe,
            faultPoint: DbFaultPoint.AfterExecution
        );
    }

    // What a retry test reads back about the saves made while armed: the contexts and entities each attempt used.
    private sealed class ArmedSaves
    {
        public bool Armed { get; set; }

        public HashSet<DbContextId> Contexts { get; } = [];

        public List<object> Entities { get; } = [];

        public bool Observe(DbContext context)
        {
            if (!Armed)
            {
                return false;
            }

            Contexts.Add(context.ContextId);
            Entities.AddRange(context.ChangeTracker.Entries().Select(entry => entry.Entity));

            return true;
        }
    }

    private sealed class KeyedCommitFailureInterceptor(bool afterCommit) : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed)
            {
                Attempts++;
                if (!afterCommit)
                {
                    throw new KeyedTransientFailureException();
                }
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => Armed && afterCommit ? throw new KeyedTransientFailureException() : Task.CompletedTask;
    }
}
