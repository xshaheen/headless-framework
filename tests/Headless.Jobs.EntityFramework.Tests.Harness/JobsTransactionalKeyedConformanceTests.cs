// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.EntityFramework.Testing;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class JobsTransactionalKeyedConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly DateTimeOffset _Due = new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task keyed_and_ordinary_writes_share_the_outer_commit_or_rollback(bool commit) =>
        _WithHostAsync(async host =>
        {
            var key = new JobKey("atomic-matrix");
            var originalPolicy = new JobOptions
            {
                Retries = 3,
                RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)],
                OnNodeDeath = NodeDeathPolicy.Retry,
            };
            var replacementPolicy = new JobOptions
            {
                Retries = 5,
                RetryDelays = [TimeSpan.FromSeconds(17), TimeSpan.FromSeconds(29)],
                OnNodeDeath = NodeDeathPolicy.Skip,
            };
            Guid? originalId = null;
            var operation = () =>
                fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, connection, transaction, ct) =>
                    {
                        var scheduler = unitOfWork.Jobs;
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                        var created = await _ScheduleAsync(unitOfWork.Jobs, key, "first", ct, policy: originalPolicy);
                        originalId = created.RunId;
                        created.Disposition.Should().Be(JobScheduleDisposition.Created);
                        created.IsProvisional.Should().BeTrue();
                        var existing = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            key,
                            "first",
                            ct,
                            policy: replacementPolicy
                        );
                        existing.Disposition.Should().Be(JobScheduleDisposition.Existing);
                        existing.RunId.Should().Be(created.RunId);
                        existing.IsProvisional.Should().BeTrue();
                        (await _ScheduleAsync(unitOfWork.Jobs, key, "different", ct))
                            .Disposition.Should()
                            .Be(JobScheduleDisposition.Conflict);
                        var replaced = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            key,
                            "first",
                            ct,
                            generation: 1,
                            policy: replacementPolicy
                        );
                        replaced.Disposition.Should().Be(JobScheduleDisposition.Replaced);
                        replaced.Generation.Should().Be(2);
                        (
                            await scheduler.CancelKeyedAsync(
                                new JobKeyScope(JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName),
                                key,
                                2,
                                ct
                            )
                        )
                            .Disposition.Should()
                            .Be(JobScheduleDisposition.Cancelled);
                        await scheduler.EnqueueAsync(new CoordinatedFacadeRequest(Guid.Empty, "ordinary"), ct);
                        // Conflict is an ordinary disposition: subsequent caller SQL must still succeed.
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                        if (!commit)
                        {
                            throw new InjectedFailureException();
                        }
                    },
                    AbortToken
                );
            await _RunCommitOrRollbackAsync(operation, commit);
            await _AssertRowCountsAsync(probeRows: commit ? 2 : 0, timeJobs: commit ? 3 : 0);
            if (commit)
            {
                var observed = await _ScheduleAsync(host.Scheduler, key, "first", AbortToken, policy: originalPolicy);
                observed.IsProvisional.Should().BeFalse();
                observed.Disposition.Should().Be(JobScheduleDisposition.Existing);
                observed.State.Should().Be(JobStatus.Cancelled);
                var store = host.Persistence;
                var original = await store.GetTimeJobByIdAsync(originalId!.Value, AbortToken);
                var current = await store.GetTimeJobByIdAsync(observed.RunId!.Value, AbortToken);
                JobsKeyedPolicyScenarios.AssertPolicy(original!, originalPolicy);
                JobsKeyedPolicyScenarios.AssertPolicy(current!, replacementPolicy);
                current!.IntentFingerprint.Should().Be(original!.IntentFingerprint);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task a_returned_error_discards_business_rows_and_enlisted_jobs(bool joined) =>
        _WithHostAsync(async host =>
        {
            var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
            Error refused = new ConflictError("test:refused", "The block refused.");
            await using var context = await _ContextAsync(host);

            var result = await factory.RunAsync<Result>(
                context,
                async (unit, ct) =>
                {
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(
                        context.Database.GetDbConnection(),
                        context.Database.CurrentTransaction!.GetDbTransaction(),
                        ct
                    );
                    (await _ScheduleAsync(unit.Jobs, new JobKey("refused"), "first", ct))
                        .IsProvisional.Should()
                        .BeTrue();
                    await unit.Jobs.EnqueueAsync(new CoordinatedFacadeRequest(Guid.Empty, "refused"), ct);

                    // Either the block that wrote returns the error, or the block it joined does.
                    return joined
                        ? await factory.RunAsync<Result>(context, (_, _) => Task.FromResult<Result>(refused), ct)
                        : refused;
                },
                AbortToken
            );

            result.TryGetError(out var error).Should().BeTrue();
            error.Should().BeSameAs(refused);
            await _AssertRowCountsAsync(probeRows: 0, timeJobs: 0);
        });

    [Fact]
    public virtual Task disposing_uncommitted_scope_discards_business_and_keyed_rows() =>
        _WithHostAsync(async host =>
        {
            var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();

            await using (var context = await _ContextAsync(host))
            await using (var transaction = await context.Database.BeginTransactionAsync(AbortToken))
            // Observed mode; disposing without CompleteAsync/RollbackAsync is treated as rolled back — mirrors the
            // pre-existing observed-unit-disposed-without-completion regression net.
            await using (var unit = factory.Enlist(context, transaction))
            {
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(
                    context.Database.GetDbConnection(),
                    transaction.GetDbTransaction(),
                    AbortToken
                );
                (await _ScheduleAsync(unit.Jobs, new JobKey("dispose"), "first", AbortToken))
                    .IsProvisional.Should()
                    .BeTrue();
            }

            await _AssertRowCountsAsync(probeRows: 0, timeJobs: 0);
        });

    [Fact]
    public virtual Task replacement_savepoint_restores_superseded_generation_on_insert_failure()
    {
        // Armed inside the transaction so the first generation's own save commits normally.
        var armed = false;
        var fault = _FailNextKeyedSave(() => armed);
        return _WithHostAsync(
            async host =>
            {
                var key = new JobKey("savepoint");
                var originalPolicy = new JobOptions
                {
                    Retries = 3,
                    RetryDelays = [TimeSpan.FromSeconds(5)],
                    OnNodeDeath = NodeDeathPolicy.Retry,
                };
                var replacementPolicy = new JobOptions
                {
                    Retries = 7,
                    RetryDelays = [TimeSpan.FromSeconds(19)],
                    OnNodeDeath = NodeDeathPolicy.MarkFailed,
                };
                var first = await _ScheduleAsync(host.Scheduler, key, "first", AbortToken, policy: originalPolicy);
                var store = host.Persistence;
                var before = await store.GetTimeJobByIdAsync(first.RunId!.Value, AbortToken);
                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, connection, transaction, ct) =>
                    {
                        armed = true;
                        var replace = () =>
                            _ScheduleAsync(unitOfWork.Jobs, key, "first", ct, generation: 1, policy: replacementPolicy);
                        await replace.Should().ThrowAsync<InjectedFailureException>();
                        (await _ScheduleAsync(unitOfWork.Jobs, key, "first", ct, policy: replacementPolicy))
                            .RunId.Should()
                            .Be(first.RunId);
                        // The failed insert must not leave generation 1 historical inside a still-usable caller transaction.
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                    },
                    AbortToken
                );
                fault.FailureCount.Should().Be(1);
                await _AssertRowCountsAsync(probeRows: 1, timeJobs: 1);
                var retained = await store.GetTimeJobByIdAsync(first.RunId!.Value, AbortToken);
                retained!.IsCurrentGeneration.Should().BeTrue();
                retained.Status.Should().Be(JobStatus.Idle);
                retained.Should().BeEquivalentTo(before);
            },
            interceptors: [fault]
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task commit_boundary_failure_is_not_replayed_and_rows_match_durable_outcome(bool afterCommit)
    {
        var fault = new CommitFailureInterceptor(afterCommit);
        return _WithHostAsync(
            async host =>
            {
                var calls = 0;
                var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
                await using var context = await _ContextAsync(host);
                fault.Enabled = true;
                var operation = async () =>
                    await factory.RunAsync(
                        context,
                        async (unit, ct) =>
                        {
                            calls++;
                            await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(
                                context.Database.GetDbConnection(),
                                context.Database.CurrentTransaction!.GetDbTransaction(),
                                ct
                            );
                            await _ScheduleAsync(unit.Jobs, new JobKey("commit-fault"), "first", ct);
                        },
                        cancellationToken: AbortToken
                    );
                if (afterCommit)
                {
                    var failure = await operation.Should().ThrowAsync<UnitOfWorkInDoubtException>();
                    failure.Which.InnerException.Should().BeSameAs(fault.Failure);
                }
                else
                {
                    var failure = await operation.Should().ThrowAsync<InjectedFailureException>();
                    failure.Which.Should().BeSameAs(fault.Failure);
                }

                fault.Enabled = false;
                calls.Should().Be(1);
                var expected = afterCommit ? 1 : 0;
                await _AssertRowCountsAsync(probeRows: expected, timeJobs: expected);
                if (afterCommit)
                {
                    (await _ScheduleAsync(host.Scheduler, new JobKey("commit-fault"), "first", AbortToken))
                        .Disposition.Should()
                        .Be(JobScheduleDisposition.Existing);
                }
            },
            interceptors: [fault]
        );
    }

    [Fact]
    public virtual Task ef_execution_strategy_retries_known_rollback_with_fresh_units_of_work() =>
        _WithHostAsync(async host =>
        {
            await using var strategyContext = await _ContextAsync(host);
            var strategy = new KnownRollbackStrategy(strategyContext);
            var attempts = 0;
            HashSet<DbContextId> contexts = [];
            await strategy.ExecuteAsync(async () =>
            {
                var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
                await using var context = await _ContextAsync(host);
                contexts.Add(context.ContextId);
                // The retry loop above is this test's OWN strategy, unrelated to the context's configured one: RunAsync
                // replays only what the context's strategy retries, which is not InjectedFailureException, so each
                // outer attempt is a fresh RunAsync with a unit of its own.
                await factory.RunAsync(
                    context,
                    async (unit, _) =>
                    {
                        attempts++;
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(
                            context.Database.GetDbConnection(),
                            context.Database.CurrentTransaction!.GetDbTransaction(),
                            AbortToken
                        );
                        await _ScheduleAsync(unit.Jobs, new JobKey("known-retry"), "first", AbortToken);
                        if (attempts == 1)
                        {
                            throw new InjectedFailureException();
                        }
                    },
                    AbortToken
                );
            });
            attempts.Should().Be(2);
            contexts.Should().HaveCount(2);
            await _AssertRowCountsAsync(probeRows: 1, timeJobs: 1);
            var observed = await _ScheduleAsync(host.Scheduler, new JobKey("known-retry"), "first", AbortToken);
            observed.Generation.Should().Be(1);
            observed.Disposition.Should().Be(JobScheduleDisposition.Existing);
        });

    [Fact]
    public virtual Task failure_before_keyed_write_rolls_back_application_state()
    {
        var fault = new SavepointFailureInterceptor();
        return _WithHostAsync(
            async host =>
            {
                fault.FailCreation = true;
                var operation = () =>
                    fixture.RunCoordinatedTransactionAsync(
                        host.Services,
                        async (_, unitOfWork, connection, transaction, ct) =>
                        {
                            await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                            await _ScheduleAsync(unitOfWork.Jobs, new JobKey("before-write"), "first", ct);
                        },
                        AbortToken
                    );
                await operation.Should().ThrowAsync<InjectedFailureException>();
                fault.Failures.Should().Be(1);
                await _AssertRowCountsAsync(probeRows: 0, timeJobs: 0);
            },
            interceptors: [fault]
        );
    }

    [Fact]
    public virtual Task coordinated_keyed_and_idempotent_writes_leave_caller_entity_unmutated_on_savepoint_rollback()
    {
        var keyedArmed = false;
        var idemArmed = false;
        var keyedFault = new SaveChangesFailureInterceptor<TimeJobEntity>(
            static _ => new InjectedFailureException(),
            row => keyedArmed && row.Entity.BusinessKey != null
        );
        var idemFault = new SaveChangesFailureInterceptor<TimeJobEntity>(
            static _ => new InjectedFailureException(),
            row => idemArmed && row.Entity.BusinessKey == null
        );

        return _WithHostAsync(
            async host =>
            {
                var writer = (Headless.Jobs.ICoordinatedJobWriter)host.Persistence;
                var keyedEntity = new TimeJobEntity
                {
                    Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
                    ScheduledAt = _Due,
                    Request = [1, 2, 3],
                };
                var childEntity = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
                    RunCondition = RunCondition.OnSuccess,
                };
                var idempotentEntity = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
                    ScheduledAt = null,
                    Request = [4, 5, 6],
                    Children = [childEntity],
                };
                TimeJobDueTimeSeeder seeder = (row, storeNow) =>
                    row.Id == idempotentEntity.Id ? storeNow.AddMinutes(5) : null;

                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, _, _, ct) =>
                    {
                        var resource = (IRelationalUnitOfWorkResource)unitOfWork.Resource!;

                        // 1. Keyed write fails inside savepoint and rolls back: caller's entity must stay clean.
                        keyedArmed = true;
                        var keyedFail = () =>
                            writer.WriteKeyedTimeJobAsync(
                                new JobKey("uow-savepoint-rollback"),
                                keyedEntity,
                                expectedGeneration: null,
                                resource,
                                ct
                            );
                        await keyedFail.Should().ThrowAsync<InjectedFailureException>();
                        keyedArmed = false;

                        keyedEntity.Id.Should().Be(Guid.Empty);
                        keyedEntity.BusinessKey.Should().BeNull();
                        keyedEntity.IntentFingerprint.Should().BeNull();
                        keyedEntity.FingerprintAlgorithm.Should().BeNull();
                        keyedEntity.Generation.Should().BeNull();
                        keyedEntity.IsCurrentGeneration.Should().BeNull();

                        // Retrying with the exact same entity inside the same recoverable UoW must succeed.
                        var keyedRetry = await writer.WriteKeyedTimeJobAsync(
                            new JobKey("uow-savepoint-rollback"),
                            keyedEntity,
                            expectedGeneration: null,
                            resource,
                            ct
                        );
                        keyedRetry.Result.Disposition.Should().Be(JobScheduleDisposition.Created);
                        keyedEntity.BusinessKey.Should().Be("uow-savepoint-rollback");
                        keyedEntity.Generation.Should().Be(1);
                        keyedEntity.IsCurrentGeneration.Should().BeTrue();

                        // 2. Idempotent write fails inside savepoint and rolls back: caller's entity and child must stay clean.
                        idemArmed = true;
                        var idemFail = () =>
                            writer.WriteIdempotentTimeJobAsync(
                                idempotentEntity,
                                "uow-idem-rollback",
                                TimeSpan.FromMinutes(10),
                                seeder,
                                resource,
                                ct
                            );
                        await idemFail.Should().ThrowAsync<InjectedFailureException>();
                        idemArmed = false;

                        idempotentEntity.ScheduledAt.Should().BeNull();
                        childEntity.Parent.Should().BeNull();
                        childEntity.ParentId.Should().BeNull();
                        childEntity.ScheduledAt.Should().BeNull();

                        // Retrying with the exact same entity inside the same recoverable UoW must succeed and copy stamps back.
                        var idemRetry = await writer.WriteIdempotentTimeJobAsync(
                            idempotentEntity,
                            "uow-idem-rollback",
                            TimeSpan.FromMinutes(10),
                            seeder,
                            resource,
                            ct
                        );
                        idemRetry.Created.Should().BeTrue();
                        idempotentEntity.ScheduledAt.Should().NotBeNull();
                        childEntity.ParentId.Should().Be(idempotentEntity.Id);
                    },
                    AbortToken
                );

                await _AssertRowCountsAsync(probeRows: 0, timeJobs: 3);
            },
            interceptors: [keyedFault, idemFault]
        );
    }

    [Fact]
    public virtual Task failed_savepoint_restoration_requires_outer_rollback()
    {
        // Armed inside the transaction so the first generation's own save commits normally.
        var armed = false;
        var insertFailure = _FailNextKeyedSave(() => armed);
        var rollbackFailure = new SavepointFailureInterceptor();
        return _WithHostAsync(
            async host =>
            {
                var key = new JobKey("rollback-required");
                var first = await _ScheduleAsync(host.Scheduler, key, "first", AbortToken);
                var operation = () =>
                    fixture.RunCoordinatedTransactionAsync(
                        host.Services,
                        async (_, unitOfWork, connection, transaction, ct) =>
                        {
                            await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                            armed = true;
                            rollbackFailure.FailRestoration = true;
                            // Propagate the rollback-required failure to the owner; only its outer rollback restores this unit.
                            await _ScheduleAsync(unitOfWork.Jobs, key, "next", ct, generation: 1);
                        },
                        AbortToken
                    );
                var failure = await operation
                    .Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage("*outer rollback and fresh unit of work are required*");
                failure
                    .Which.InnerException.Should()
                    .BeOfType<AggregateException>()
                    .Which.InnerExceptions.Should()
                    .HaveCount(2);
                insertFailure.FailureCount.Should().Be(1);
                rollbackFailure.Failures.Should().Be(1);
                await _AssertRowCountsAsync(probeRows: 0, timeJobs: 1);
                var retained = await host.Persistence.GetTimeJobByIdAsync(first.RunId!.Value, AbortToken);
                retained!.IsCurrentGeneration.Should().BeTrue();
                retained.Status.Should().Be(JobStatus.Idle);
            },
            interceptors: [insertFailure, rollbackFailure]
        );
    }

    private async Task _WithHostAsync(
        Func<StartedJobsHost, Task> body,
        IInterceptor[]? interceptors = null,
        TimeProvider? clock = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        await fixture.ResetDatabaseAsync(AbortToken);
        await using var host = new StartedJobsHost(
            fixture.BuildCoordinatedEnqueueHost<JobsDbContext>(
                "transactional-keyed",
                options =>
                {
                    if (interceptors is { Length: > 0 })
                    {
                        options.AddInterceptors(interceptors);
                    }
                },
                timeProvider: clock,
                configureServices: registrations =>
                {
                    registrations.AddEntityFrameworkUnitOfWork();
                    configureServices?.Invoke(registrations);
                }
            ),
            started: false
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host.Host, AbortToken);
        await fixture.CreateProbeTableAsync(AbortToken);
        await host.Host.StartAsync(AbortToken);
        host.MarkStarted();
        await body(host);
    }

    private static async Task _RunCommitOrRollbackAsync(Func<Task> operation, bool commit)
    {
        if (commit)
        {
            await operation();
        }
        else
        {
            await operation.Should().ThrowAsync<InjectedFailureException>();
        }
    }

    private async Task _AssertRowCountsAsync(int probeRows, int timeJobs)
    {
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(probeRows);
        (await fixture.CountTimeJobsAsync(AbortToken)).Should().Be(timeJobs);
    }

    private Task<JobsDbContext> _ContextAsync(StartedJobsHost host) =>
        host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(AbortToken);

    // The unit's receiver: the write enlists in its transaction.
    private static Task<JobScheduleResult> _ScheduleAsync(
        UnitOfWorkJobs jobs,
        JobKey key,
        string payload,
        CancellationToken ct,
        long? generation = null,
        DateTimeOffset? due = null,
        JobOptions? policy = null
    )
    {
        var request = new CoordinatedFacadeRequest(Guid.Empty, payload);
        var options = policy ?? new JobOptions();
        return generation is { } observed
            ? jobs.ReplaceKeyedAsync(key, observed, request, due ?? _Due, options, ct)
            : jobs.ScheduleKeyedAsync(key, request, due ?? _Due, options, ct);
    }

    // The injected scheduler: a write outside the unit.
    private static Task<JobScheduleResult> _ScheduleAsync(
        IJobScheduler scheduler,
        JobKey key,
        string payload,
        CancellationToken ct,
        long? generation = null,
        DateTimeOffset? due = null,
        JobOptions? policy = null
    )
    {
        var request = new CoordinatedFacadeRequest(Guid.Empty, payload);
        var options = policy ?? new JobOptions();
        return generation is { } observed
            ? scheduler.ReplaceKeyedAsync(key, observed, request, due ?? _Due, options, ct)
            : scheduler.ScheduleKeyedAsync(key, request, due ?? _Due, options, ct);
    }

    // Fails the first save that carries a keyed time job once the test arms it.
    private static SaveChangesFailureInterceptor<TimeJobEntity> _FailNextKeyedSave(Func<bool> isArmed) =>
        new(static _ => new InjectedFailureException(), row => isArmed() && row.Entity.BusinessKey != null);

    public sealed class InjectedFailureException : Exception;

    private sealed class CommitFailureInterceptor(bool afterCommit) : DbTransactionInterceptor
    {
        public InjectedFailureException Failure { get; } = new();
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (Enabled && !afterCommit)
            {
                throw Failure;
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => Enabled && afterCommit ? throw Failure : Task.CompletedTask;
    }

    private sealed class SavepointFailureInterceptor : DbTransactionInterceptor
    {
        public bool FailCreation { get; set; }
        public bool FailRestoration { get; set; }
        public int Failures { get; private set; }

        public override ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (FailCreation)
            {
                FailCreation = false;
                Failures++;
                throw new InjectedFailureException();
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (FailRestoration)
            {
                FailRestoration = false;
                Failures++;
                throw new InjectedFailureException();
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class KnownRollbackStrategy(DbContext context)
        : ExecutionStrategy(context, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is InjectedFailureException;
    }
}
