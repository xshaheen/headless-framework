// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Primitives;
using Headless.Sql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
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
            await using var connection = host.CreateStoreConnection();

            var result = await fixture.RunUnitAsync<Result>(
                factory,
                connection,
                async (unit, ct) =>
                {
                    var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(
                        resource.Connection,
                        resource.Transaction,
                        ct
                    );
                    (await _ScheduleAsync(unit.Jobs, new JobKey("refused"), "first", ct))
                        .IsProvisional.Should()
                        .BeTrue();
                    await unit.Jobs.EnqueueAsync(new CoordinatedFacadeRequest(Guid.Empty, "refused"), ct);

                    // Either the block that wrote returns the error, or the block it joined does.
                    return joined
                        ? await fixture.RunUnitAsync<Result>(
                            factory,
                            connection,
                            (_, _) => Task.FromResult<Result>(refused),
                            IsolationLevel.ReadCommitted,
                            ct
                        )
                        : refused;
                },
                IsolationLevel.ReadCommitted,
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

            await using (var connection = host.CreateStoreConnection())
            {
                await connection.OpenAsync(AbortToken);
                await using var transaction = await connection.BeginTransactionAsync(AbortToken);
                // Observed mode: a unit disposed without a completion counts as rolled back.
                await using var unit = factory.Enlist(new FixedRelationalResource(connection, transaction));

                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, AbortToken);
                (await _ScheduleAsync(unit.Jobs, new JobKey("dispose"), "first", AbortToken))
                    .IsProvisional.Should()
                    .BeTrue();
            }

            await _AssertRowCountsAsync(probeRows: 0, timeJobs: 0);
        });

    [Fact]
    public virtual Task a_failed_replacement_is_undone_only_by_the_outer_rollback()
    {
        var table = new JobsRelationalTables(fixture.Dialect, HeadlessStorageDefaults.Schema).TimeJobs;
        // The promotion of the new generation is sent after the old one is retired, so failing it leaves no current one.
        var promotion = $"SET {table.IsCurrentGeneration} = {fixture.Dialect.BooleanLiteral(true)}";
        var fault = new JobsCommandFault(
            command => command.CommandText.Contains(promotion, StringComparison.Ordinal),
            static () => new JobsInjectedFault()
        );

        return _WithHostAsync(
            async host =>
            {
                var key = new JobKey("replace-fault");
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

                var operation = () =>
                    fixture.RunCoordinatedTransactionAsync(
                        host.Services,
                        async (_, unitOfWork, connection, transaction, ct) =>
                        {
                            await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                            fault.Arm();
                            var replace = () =>
                                _ScheduleAsync(
                                    unitOfWork.Jobs,
                                    key,
                                    "first",
                                    ct,
                                    generation: 1,
                                    policy: replacementPolicy
                                );
                            await replace.Should().ThrowAsync<JobsInjectedFault>();

                            // The store opened no savepoint, so the caller's transaction still holds the half-done
                            // replacement and only its owner can undo it.
                            await using var command = connection.CreateCommand();
                            command.Transaction = transaction;
                            command.CommandText =
                                $"SELECT COUNT(*) FROM {table.Sql} WHERE {table.IsCurrentGeneration} = {fixture.Dialect.BooleanLiteral(true)}";
                            Convert
                                .ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)
                                .Should()
                                .Be(0);

                            throw new InjectedFailureException();
                        },
                        AbortToken
                    );

                await operation.Should().ThrowAsync<InjectedFailureException>();
                fault.Fired.Should().BeTrue();
                await _AssertRowCountsAsync(probeRows: 0, timeJobs: 1);
                var retained = await store.GetTimeJobByIdAsync(first.RunId!.Value, AbortToken);
                retained!.IsCurrentGeneration.Should().BeTrue();
                retained.Status.Should().Be(JobStatus.Idle);
                retained.Should().BeEquivalentTo(before);
            },
            fault
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task commit_boundary_failure_is_not_replayed_and_rows_match_durable_outcome(bool afterCommit)
    {
        var fault = new JobsCommitFault(afterCommit);

        return _WithHostAsync(
            async host =>
            {
                var calls = 0;
                await using var connection = host.CreateStoreConnection();
                await fixture.ArmCommitFaultAsync(fault, AbortToken);
#pragma warning disable CA2025 // False positive: the unit is awaited below, before the connection's scope ends.
                var operation = () =>
                    fixture.RunUnitAsync(
                        host.Services,
                        connection,
                        async (unit, unitConnection, transaction, ct) =>
                        {
                            calls++;
                            await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(
                                unitConnection,
                                transaction,
                                ct
                            );
                            await _ScheduleAsync(unit.Jobs, new JobKey("commit-fault"), "first", ct);
                        },
                        AbortToken
                    );
#pragma warning restore CA2025

                if (afterCommit)
                {
                    var failure = await operation.Should().ThrowAsync<UnitOfWorkInDoubtException>();
                    failure.Which.InnerException.Should().BeOfType<JobsInjectedFault>();
                }
                else
                {
                    await operation.Should().ThrowAsync<DbException>();
                }

                (await fixture.DisarmCommitFaultAsync(fault, AbortToken)).Should().Be(1);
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
            fault
        );
    }

    [Fact]
    public virtual Task a_block_run_again_after_a_rollback_creates_one_first_generation() =>
        _WithHostAsync(async host =>
        {
            var key = new JobKey("known-retry");
            var attempts = 0;

            async Task AttemptAsync()
            {
                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, connection, transaction, ct) =>
                    {
                        attempts++;
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                        await _ScheduleAsync(unitOfWork.Jobs, key, "first", ct);

                        if (attempts == 1)
                        {
                            throw new InjectedFailureException();
                        }
                    },
                    AbortToken
                );
            }

            await FluentActions.Awaiting(AttemptAsync).Should().ThrowAsync<InjectedFailureException>();
            await AttemptAsync();

            await _AssertRowCountsAsync(probeRows: 1, timeJobs: 1);
            var observed = await _ScheduleAsync(host.Scheduler, key, "first", AbortToken);
            observed.Generation.Should().Be(1);
            observed.Disposition.Should().Be(JobScheduleDisposition.Existing);
        });

    [Fact]
    public virtual Task failure_before_keyed_write_rolls_back_application_state()
    {
        var fault = new JobsCommandFault(static _ => true, static () => new JobsInjectedFault());

        return _WithHostAsync(
            async host =>
            {
                var operation = () =>
                    fixture.RunCoordinatedTransactionAsync(
                        host.Services,
                        async (_, unitOfWork, connection, transaction, ct) =>
                        {
                            await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                            fault.Arm();
                            await _ScheduleAsync(unitOfWork.Jobs, new JobKey("before-write"), "first", ct);
                        },
                        AbortToken
                    );

                await operation.Should().ThrowAsync<JobsInjectedFault>();
                fault.Fired.Should().BeTrue();
                await _AssertRowCountsAsync(probeRows: 0, timeJobs: 0);
            },
            fault
        );
    }

    [Fact]
    public virtual Task a_failed_coordinated_keyed_or_idempotent_write_leaves_the_caller_entity_unmutated()
    {
        var table = new JobsRelationalTables(fixture.Dialect, HeadlessStorageDefaults.Schema).TimeJobs;
        // The insert is sent after the store has stamped the row it writes, and failing it before it reaches the server
        // leaves nothing behind, so the same unit can retry with the same entity.
        var fault = new JobsCommandFault(
            command => command.CommandText.Contains($"INSERT INTO {table.Sql} (", StringComparison.Ordinal),
            static () => new InjectedFailureException()
        );

        return _WithHostAsync(
            async host =>
            {
                var writer = (ICoordinatedJobWriter)host.Persistence;
                var keyed = new TimeJobEntity
                {
                    Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
                    ScheduledAt = _Due,
                    Request = [1, 2, 3],
                };
                var child = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
                    RunCondition = RunCondition.OnSuccess,
                };
                var idempotent = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
                    Request = [4, 5, 6],
                    Children = [child],
                };
                TimeJobDueTimeSeeder seeder = (row, storeNow) =>
                    row.Id == idempotent.Id ? storeNow.AddMinutes(5) : null;

                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, _, _, ct) =>
                    {
                        var resource = (IRelationalUnitOfWorkResource)unitOfWork.Resource!;
                        Task<KeyedJobWriteResult> WriteKeyedAsync() =>
                            writer.WriteKeyedTimeJobAsync(
                                new JobKey("caller-entity"),
                                keyed,
                                expectedGeneration: null,
                                resource,
                                ct
                            );
                        Task<JobIdempotencyEnqueueResult> WriteIdempotentAsync() =>
                            writer.WriteIdempotentTimeJobAsync(
                                idempotent,
                                "caller-entity",
                                TimeSpan.FromMinutes(10),
                                seeder,
                                resource,
                                ct
                            );

                        fault.Arm();
                        var keyedFailure = WriteKeyedAsync;
                        await keyedFailure.Should().ThrowAsync<InjectedFailureException>();

                        keyed.Id.Should().Be(Guid.Empty);
                        keyed.BusinessKey.Should().BeNull();
                        keyed.IntentFingerprint.Should().BeNull();
                        keyed.FingerprintAlgorithm.Should().BeNull();
                        keyed.Generation.Should().BeNull();
                        keyed.IsCurrentGeneration.Should().BeNull();

                        (await WriteKeyedAsync()).Result.Disposition.Should().Be(JobScheduleDisposition.Created);
                        keyed.BusinessKey.Should().Be("caller-entity");
                        keyed.Generation.Should().Be(1);
                        keyed.IsCurrentGeneration.Should().BeTrue();

                        fault.Arm();
                        var idempotentFailure = WriteIdempotentAsync;
                        await idempotentFailure.Should().ThrowAsync<InjectedFailureException>();

                        idempotent.ScheduledAt.Should().BeNull();
                        child.Parent.Should().BeNull();
                        child.ParentId.Should().BeNull();
                        child.ScheduledAt.Should().BeNull();

                        (await WriteIdempotentAsync()).Created.Should().BeTrue();
                        idempotent.ScheduledAt.Should().NotBeNull();
                        child.ParentId.Should().Be(idempotent.Id);
                    },
                    AbortToken
                );

                await _AssertRowCountsAsync(probeRows: 0, timeJobs: 3);
            },
            fault
        );
    }

    private async Task _WithHostAsync(
        Func<StartedJobsHost, Task> body,
        JobsCommandInterceptor? interceptor = null,
        TimeProvider? clock = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        await fixture.ResetDatabaseAsync(AbortToken);
        await using var host = new StartedJobsHost(
            fixture.BuildCoordinatedEnqueueHost(
                "transactional-keyed",
                interceptor: interceptor,
                timeProvider: clock,
                configureServices: configureServices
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

    public sealed class InjectedFailureException : Exception;
}
