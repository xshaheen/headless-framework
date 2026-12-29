// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-provider conformance for atomic job enqueue via commit coordination (separate from the distributed-lock
/// coordination suite in <c>JobsCoordinationConformanceTests</c>). Proves the EF coordinated-write seam and the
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
/// here: the real EF/Postgres/SqlServer enlist always captures a non-null transaction and always exposes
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

    [Fact]
    public virtual async Task coordinated_save_hooks_isolate_tracked_entries_per_context()
    {
        var ct = AbortToken;
        var observer = new SavePipelineObserver();

        await fixture.ResetDatabaseAsync(ct);
        await using var host = new StartedJobsHost(
            fixture.BuildCoordinatedEnqueueHost<ObservableJobsDbContext>("node-a", options =>
                options.AddInterceptors(new SavePipelineInterceptor(observer))
            ),
            started: false
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<ObservableJobsDbContext>(host.Host, ct);
        await host.Host.StartAsync(ct);
        host.MarkStarted();
        ObservableJobsDbContext.Observer = observer;

        try
        {
            var probe = new SaveHookProbe { Id = Guid.NewGuid() };
            var job = _TimeJob();

            await fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, connection, transaction, innerCt) =>
                {
                    var manager = unitOfWork.TimeJobs<TimeJobEntity>();
                    await using var scope = host.Services.CreateAsyncScope();
                    var caller = scope.ServiceProvider.GetRequiredService<ObservableJobsDbContext>();
                    caller.Database.SetDbConnection(connection, contextOwnsConnection: false);

                    // The caller uses the store's context type, so it joins the transaction inside its strategy too.
                    await caller
                        .Database.CreateExecutionStrategy()
                        .ExecuteAsync(
                            async strategyCt =>
                            {
                                await caller.Database.UseTransactionAsync(transaction, strategyCt);

                                observer.Reset();
                                observer.RegisterCaller(caller.ContextId.InstanceId);
                                caller.Add(probe);

                                (await manager.AddAsync(job, strategyCt)).Should().NotBeNull();
                                await caller.SaveChangesAsync(strategyCt);
                            },
                            innerCt
                        );
                },
                ct
            );

            // EF hooks execute once per SaveChangesAsync call. The contract is tracker isolation between the
            // caller and coordinated contexts, not one global hook invocation per ambient transaction.
            var invocations = observer.Invocations;
            invocations.Should().HaveCount(4);
            invocations.Select(x => x.ContextId).Distinct().Should().HaveCount(2);

            SavePipelineMarker[] expectedMarkers =
            [
                new(SaveHookKind.Override, SaveContextRole.Caller, nameof(SaveHookProbe), probe.Id),
                new(SaveHookKind.Interceptor, SaveContextRole.Caller, nameof(SaveHookProbe), probe.Id),
                new(SaveHookKind.Override, SaveContextRole.Coordinated, nameof(TimeJobEntity), job.Id),
                new(SaveHookKind.Interceptor, SaveContextRole.Coordinated, nameof(TimeJobEntity), job.Id),
            ];

            var markers = invocations
                .SelectMany(invocation =>
                    invocation.Entries.Select(entry => new SavePipelineMarker(
                        invocation.Hook,
                        invocation.Role,
                        entry.EntityType,
                        entry.EntityId
                    ))
                )
                .CountBy(marker => marker)
                .ToDictionary();

            markers.Should().HaveCount(expectedMarkers.Length);
            foreach (var marker in expectedMarkers)
            {
                _AssertInvocation(invocations, marker);
                markers.TryGetValue(marker, out var count).Should().BeTrue();
                count.Should().Be(1);
            }

            (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
            (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
        }
        finally
        {
            ObservableJobsDbContext.Observer = null;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task domain_message_and_job_commit_or_roll_back_atomically(bool commit)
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
                await unitOfWork.TimeJobs<TimeJobEntity>().AddAsync(job, innerCt);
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
                (await unitOfWork.TimeJobs<TimeJobEntity>().AddAsync(_TimeJob(), innerCt)).Should().NotBeNull();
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
        var contexts = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await contexts.CreateDbContextAsync(ct);
        List<Guid> scheduledIds = [];

        // when
        await host
            .Services.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (unit, innerCt) =>
                {
                    var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "rehearsed");
                    scheduledIds.Add(await unit.Jobs.EnqueueAsync(request, cancellationToken: innerCt));
                },
                cancellationToken: ct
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
                await unitOfWork.TimeJobs<TimeJobEntity>().AddAsync(_TimeJob(), innerCt);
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

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) =>
            {
                var manager = unitOfWork.TimeJobs<TimeJobEntity>();
                (await manager.AddAsync(_TimeJob(), innerCt)).Should().NotBeNull();
                (await manager.AddAsync(_TimeJob(), innerCt)).Should().NotBeNull();
            },
            ct
        );

        (await fixture.CountTimeJobsAsync(ct)).Should().Be(2);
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
                (await unitOfWork.TimeJobs<TimeJobEntity>().AddBatchAsync([_TimeJob(), _TimeJob()], innerCt))
                    .Should()
                    .HaveCount(2),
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
                var manager = unitOfWork.CronJobs<CronJobEntity>();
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

    private static void _AssertInvocation(
        IReadOnlyCollection<SavePipelineInvocation> invocations,
        SavePipelineMarker marker
    )
    {
        var invocation = invocations.Should().ContainSingle(x => x.Hook == marker.Hook && x.Role == marker.Role).Which;
        invocation.Ordinal.Should().Be(1);
        invocation
            .Entries.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new TrackedEntry(marker.EntityType, marker.EntityId));
    }

    private sealed class ObservableJobsDbContext(DbContextOptions<ObservableJobsDbContext> options)
        : JobsDbContext<TimeJobEntity, CronJobEntity>(options)
    {
        public static SavePipelineObserver? Observer { get; set; }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Observer?.Record(SaveHookKind.Override, this);
            return base.SaveChangesAsync(cancellationToken);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<SaveHookProbe>(builder =>
            {
                builder.ToTable("jobs_probe");
                builder.HasKey(x => x.Id);
            });
        }
    }

    private sealed class SavePipelineInterceptor(SavePipelineObserver observer) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (eventData.Context is not null)
            {
                observer.Record(SaveHookKind.Interceptor, eventData.Context);
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class SavePipelineObserver
    {
        private readonly Lock _lock = new();
        private readonly List<SavePipelineInvocation> _invocations = [];
        private Guid? _callerContextId;

        public IReadOnlyCollection<SavePipelineInvocation> Invocations
        {
            get
            {
                lock (_lock)
                {
                    return [.. _invocations];
                }
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _callerContextId = null;
                _invocations.Clear();
            }
        }

        public void RegisterCaller(Guid contextId)
        {
            lock (_lock)
            {
                _callerContextId = contextId;
            }
        }

        public void Record(SaveHookKind hook, DbContext context)
        {
            lock (_lock)
            {
                if (_callerContextId is null)
                {
                    return;
                }
            }

            var contextId = context.ContextId.InstanceId;
            TrackedEntry[] entries =
            [
                .. context
                    .ChangeTracker.Entries()
                    .Where(x => x.State is EntityState.Added or EntityState.Modified)
                    .Select(x => new TrackedEntry(x.Metadata.ClrType.Name, (Guid)x.Property("Id").CurrentValue!))
                    .OrderBy(x => x.EntityType, StringComparer.Ordinal)
                    .ThenBy(x => x.EntityId),
            ];

            lock (_lock)
            {
                var callerContextId = _callerContextId;
                if (callerContextId is null)
                {
                    return;
                }

                var role = contextId == callerContextId ? SaveContextRole.Caller : SaveContextRole.Coordinated;
                var ordinal = _invocations.Count(x => x.Hook == hook && x.ContextId == contextId) + 1;
                _invocations.Add(new SavePipelineInvocation(hook, role, contextId, ordinal, entries));
            }
        }
    }

    private sealed class SaveHookProbe
    {
        public Guid Id { get; set; }
    }

    private sealed record TrackedEntry(string EntityType, Guid EntityId);

    private sealed record SavePipelineInvocation(
        SaveHookKind Hook,
        SaveContextRole Role,
        Guid ContextId,
        int Ordinal,
        IReadOnlyCollection<TrackedEntry> Entries
    );

    private sealed record SavePipelineMarker(SaveHookKind Hook, SaveContextRole Role, string EntityType, Guid EntityId);

    private enum SaveHookKind
    {
        Override,
        Interceptor,
    }

    private enum SaveContextRole
    {
        Caller,
        Coordinated,
    }
}
