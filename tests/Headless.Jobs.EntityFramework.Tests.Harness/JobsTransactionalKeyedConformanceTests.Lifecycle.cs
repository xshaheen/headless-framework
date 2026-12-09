// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class JobsTransactionalKeyedConformanceTests<TFixture>
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public virtual Task preflight_rejects_owned_or_different_configured_connections_without_touching_caller(
        bool onConfiguring,
        bool owned
    ) =>
        _WithHostAsync(async host =>
        {
            await fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, _, connection, transaction, ct) =>
                {
                    await using var different = fixture.CreateConnection();
                    var parsed = new DbConnectionStringBuilder { ConnectionString = different.ConnectionString };
                    parsed[parsed.ContainsKey("Initial Catalog") ? "Initial Catalog" : "Database"] =
                        "jobs_different_database";
                    different.ConnectionString = parsed.ConnectionString;
                    var configured = owned ? connection : different;
                    await _RunWithOverrideHostAsync(
                        "preflight-reject",
                        onConfiguring ? configured : null,
                        owned,
                        options =>
                        {
                            if (!onConfiguring)
                            {
                                var relational = RelationalOptionsExtension
                                    .Extract(options.Options)
                                    .WithConnection(configured, owned);
                                ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(relational);
                            }
                        },
                        connection,
                        transaction,
                        async (unit, innerCt) =>
                        {
                            var write = () => unit.TimeJobs<TimeJobEntity>().AddAsync(_NewTimeJob(), innerCt);
                            await write
                                .Should()
                                .ThrowAsync<InvalidOperationException>()
                                .WithMessage(owned ? "*must not own*" : "*belongs to another database*");
                            connection
                                .State.Should()
                                .Be(
                                    ConnectionState.Open,
                                    "preflight disposal must preserve the caller before host disposal"
                                );
                        },
                        ct: ct
                    );
                },
                AbortToken
            );
            await _AssertRowCountsAsync(probeRows: 1, timeJobs: 0);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task same_database_on_configuring_override_borrows_exact_caller_handles(bool keyed) =>
        _WithHostAsync(async host =>
        {
            await fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, _, connection, transaction, ct) =>
                {
                    await using var configured = fixture.CreateConnection();
                    var observer = new BorrowedHandleObserver(connection, transaction);
                    await _RunWithOverrideHostAsync(
                        "preflight-compatible",
                        configured,
                        ownsConnection: false,
                        options => options.AddInterceptors(observer),
                        connection,
                        transaction,
                        async (unit, innerCt) =>
                        {
                            if (keyed)
                            {
                                (await _ScheduleAsync(unit.Jobs, new JobKey("configured-override"), "first", innerCt))
                                    .IsProvisional.Should()
                                    .BeTrue();
                            }
                            else
                            {
                                await unit.TimeJobs<TimeJobEntity>().AddAsync(_NewTimeJob(), innerCt);
                            }

                            // Observed mode: CompleteAsync only drains the registered OnCompleted callbacks here — the
                            // real commit belongs to the outer coordinated block's own unit.
                            await unit.CompleteAsync(innerCt);
                            observer.Writes.Should().Be(1);
                        },
                        afterDispose: () => configured.State.Should().Be(ConnectionState.Closed),
                        ct: ct
                    );
                },
                AbortToken
            );
            await _AssertRowCountsAsync(probeRows: 1, timeJobs: 1);
        });

    [Fact]
    public virtual Task post_commit_restart_failure_keeps_deadline_recoverable_by_polling()
    {
        var scheduler = new ThrowingRestartScheduler();
        return _WithHostAsync(
            async host =>
            {
                scheduler.Armed = true;
                JobScheduleResult? deadline = null;
                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, connection, transaction, ct) =>
                    {
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
                        deadline = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            new JobKey("restart-failure"),
                            "first",
                            ct,
                            due: DateTimeOffset.UtcNow.AddMinutes(-2)
                        );
                        scheduler.Failures.Should().Be(0);
                    },
                    AbortToken
                );
                // The commit callback only hands JobsPostCommitSignalService a signal (JobsPostCommitSignal.cs); the
                // scheduler restart itself runs on that hosted worker's own channel-drain loop, off the commit path.
                // Wait for that restart instead of asserting immediately after the commit returns.
                await scheduler.FailureObserved.Bounded(TimeSpan.FromSeconds(5));
                scheduler.Failures.Should().Be(1);
                await _AssertRowCountsAsync(probeRows: 1, timeJobs: 1);
                var store = host.Persistence;
                var claimed = await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);
                var claimedId = claimed.Should().ContainSingle().Which.Id;
                claimedId.Should().Be(deadline!.RunId!.Value);
                (await store.GetTimeJobByIdAsync(claimedId, AbortToken))!.BusinessKey.Should().Be("restart-failure");
            },
            configureServices: services => services.AddSingleton<IJobsHostScheduler>(scheduler)
        );
    }

    [Fact]
    public virtual Task keyed_due_eligibility_and_claim_lease_use_store_time_under_node_skew() =>
        _WithHostAsync(
            async host =>
            {
                JobScheduleResult? future = null;
                JobScheduleResult? eligible = null;
                var before = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(AbortToken));
                ((FastNodeClock)host.Services.GetRequiredService<TimeProvider>()).UtcNow = before.AddHours(1);
                await fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, _, _, ct) =>
                    {
                        future = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            new JobKey("store-future"),
                            "first",
                            ct,
                            due: before.AddMinutes(20)
                        );
                        eligible = await _ScheduleAsync(
                            unitOfWork.Jobs,
                            new JobKey("store-due"),
                            "first",
                            ct,
                            due: before.AddMinutes(-2)
                        );
                    },
                    AbortToken
                );
                var store = host.Persistence;
                var stored = await store.GetTimeJobByIdAsync(future!.RunId!.Value, AbortToken);
                var beforeClaim = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(AbortToken));
                // SQL Server's EF-translated GETUTCDATE rounds to milliseconds; allow precision, not node/store skew.
                var precision = TimeSpan.FromMilliseconds(10);
                stored!.CreatedAt.Should().BeOnOrAfter(before - precision).And.BeOnOrBefore(beforeClaim + precision);
                var claimed = await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);
                var afterClaim = new DateTimeOffset(await fixture.ReadStoreUtcNowAsync(AbortToken));
                var due = claimed.Should().ContainSingle().Which;
                due.Id.Should().Be(eligible!.RunId!.Value);
                // Pickup projections contain execution inputs; the persisted row owns claim and key metadata.
                var leased = await store.GetTimeJobByIdAsync(due.Id, AbortToken);
                leased!.BusinessKey.Should().Be("store-due");
                leased.Lease.ExpiresAt.Should().NotBeNull();
                var leaseDuration = host.Services.GetRequiredService<SchedulerOptionsBuilder>().LeaseDuration;
                leased
                    .Lease.ExpiresAt!.Value.Should()
                    .BeOnOrAfter(beforeClaim + leaseDuration - precision)
                    .And.BeOnOrBefore(afterClaim + leaseDuration + precision);
            },
            clock: new FastNodeClock()
        );

    private static TimeJobEntity _NewTimeJob() =>
        new()
        {
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ExecutionTime = _Due.UtcDateTime,
        };

    // Builds an ENTIRELY SEPARATE DI container (with OverrideJobsDbContext), enlists the caller's outer
    // connection/transaction in observed mode through ITS factory, runs the body, and asserts the caller's handle
    // survived both context and host disposal before inserting a probe row on the still-live transaction.
    private async Task _RunWithOverrideHostAsync(
        string nodeId,
        DbConnection? connectionOverride,
        bool ownsConnection,
        Action<DbContextOptionsBuilder> configureOptions,
        DbConnection connection,
        DbTransaction transaction,
        Func<IUnitOfWork, CancellationToken, Task> body,
        Action? afterDispose = null,
        CancellationToken ct = default
    )
    {
        OverrideJobsDbContext.ConnectionOverride = connectionOverride;
        OverrideJobsDbContext.OwnsConnection = ownsConnection;
        try
        {
            using (var separate = fixture.BuildCoordinatedEnqueueHost<OverrideJobsDbContext>(nodeId, configureOptions))
            {
                await using var unit = separate
                    .Services.GetRequiredService<IUnitOfWorkFactory>()
                    .Enlist(new FixedRelationalResource(connection, transaction));
                await body(unit, ct);
            }

            // Assert after the context AND its host are disposed: neither may close the caller's handle.
            connection.State.Should().Be(ConnectionState.Open);
            transaction.Connection.Should().BeSameAs(connection);
            afterDispose?.Invoke();
            await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
        }
        finally
        {
            OverrideJobsDbContext.ConnectionOverride = null;
        }
    }

    private sealed class OverrideJobsDbContext(DbContextOptions<OverrideJobsDbContext> options)
        : JobsDbContext<TimeJobEntity, CronJobEntity>(options)
    {
        public static DbConnection? ConnectionOverride { get; set; }
        public static bool OwnsConnection { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (ConnectionOverride is not null)
            {
                var relational = RelationalOptionsExtension
                    .Extract(optionsBuilder.Options)
                    .WithConnection(ConnectionOverride, OwnsConnection);
                ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(relational);
            }
        }
    }

    private sealed class BorrowedHandleObserver(DbConnection connection, DbTransaction transaction)
        : SaveChangesInterceptor
    {
        public int Writes { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            eventData.Context!.Database.GetDbConnection().Should().BeSameAs(connection);
            eventData.Context.Database.CurrentTransaction!.GetDbTransaction().Should().BeSameAs(transaction);
            Writes++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FastNodeClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow.AddHours(1);

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class ThrowingRestartScheduler : IJobsHostScheduler
    {
        private readonly TaskCompletionSource _failureObserved = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public bool Armed { get; set; }
        public int Failures { get; private set; }

        // Completes once the post-commit worker has called the throwing restart.
        public Task FailureObserved => _failureObserved.Task;

        public bool IsRunning => false;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void RestartIfNeeded(DateTime? dueAtStoreUtc) { }

        public void Restart()
        {
            if (Armed)
            {
                Failures++;
                _failureObserved.TrySetResult();
                throw new InjectedFailureException();
            }
        }
    }
}
