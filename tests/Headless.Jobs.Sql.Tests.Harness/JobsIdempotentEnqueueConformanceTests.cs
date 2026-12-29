// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider conformance for idempotent enqueue: the reservation lifecycle (new, hit, expired race, scope and
/// descriptor isolation, terminal-state independence, coordinated rollback, process-retry shape) must hold
/// identically on PostgreSQL and SQL Server through the real scheduler surface.
/// </summary>
public abstract class JobsIdempotentEnqueueConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly TimeSpan _Ttl = TimeSpan.FromMinutes(10);

    [Fact]
    public virtual async Task same_key_inside_ttl_dedups_to_first_job()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("idem-a", cancellationToken: ct);
        var first = await _EnqueueAsync(host.Scheduler, "first", "dedup-key", ct);
        var second = await _EnqueueAsync(host.Scheduler, "second-payload", "dedup-key", ct);

        second.Should().Be(first, "a repeat inside the TTL observes the reservation, payload is not identity");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
    }

    [Theory]
    [InlineData(8, 0)]
    [InlineData(6, 3)]
    public virtual async Task expired_reservation_is_replaced_by_exactly_one_new_job(int callers, int sweepers)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("idem-race", cancellationToken: ct);
        var key = sweepers > 0 ? "sweep-race" : "expired-key";
        var first = await _EnqueueAsync(host.Scheduler, "first", key, ct);
        await _BackdateReservationAsync(host, key, ct);

        var manager = host.Services.GetRequiredService<IInternalJobManager>();
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = new Guid[callers];
        var enqueues = Enumerable
            .Range(0, callers)
            .Select(async i =>
            {
                await barrier.Task.WaitAsync(ct);
                results[i] = await _EnqueueAsync(host.Scheduler, $"race-{i}", key, ct);
            });
        var sweeps = Enumerable
            .Range(0, sweepers)
            .Select(async _ =>
            {
                await barrier.Task.WaitAsync(ct);
                await manager.DeleteExpiredIdempotencyReservationsAsync(ct);
            });
        var tasks = enqueues.Concat(sweeps).ToArray();
        barrier.SetResult();
        await Task.WhenAll(tasks);

        var distinct = results.Distinct().ToArray();
        distinct.Should().ContainSingle("post-expiry contenders must all observe the one winner");
        distinct[0].Should().NotBe(first, "the expired reservation's job is not the new winner");
        (await _ReservationKeysAsync(host, ct)).Should().Equal(key);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(2, "first job + exactly one replacement");
    }

    [Fact]
    public virtual async Task different_descriptor_or_scope_does_not_dedup()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("idem-c", cancellationToken: ct);

        var facade = await _EnqueueAsync(host.Scheduler, "v", "shared-key", ct);
        var plain = await host.Scheduler.EnqueueAsync<CoordinatedJob>(_Options("shared-key"), ct);
        plain.Should().NotBe(facade, "a different function is a different reservation identity");

        var system = await _EnqueueAsync(host.Scheduler, "s", "shared-key", ct);
        system.Should().Be(facade, "same function + key + system scope dedups");
        var tenanted = await _EnqueueAsync(host.Scheduler, "t", "shared-key", "tenant-alpha", ct);
        tenanted.Should().NotBe(facade, "tenant scope and system scope never share a reservation");
        tenanted.Should().NotBe(plain, "tenant scope and system scope never share a reservation");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(3, "facade + plain + tenanted; system call was a hit");
    }

    [Fact]
    public virtual async Task job_terminal_state_and_retention_delete_do_not_release_key()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("idem-d", cancellationToken: ct);
        var first = await _EnqueueAsync(host.Scheduler, "first", "terminal-key", ct);

        await host.TimeJobs.DeleteAsync(first, ct);
        var afterDelete = await _EnqueueAsync(host.Scheduler, "after-delete", "terminal-key", ct);

        afterDelete.Should().Be(first, "a deleted job does not release an unexpired reservation");
    }

    [Fact]
    public virtual async Task coordinated_rollback_discards_reservation_and_job_together()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "idem-e",
            createProbeTable: true,
            cancellationToken: ct
        );
        var sentinel = new InvalidOperationException("force rollback");

        var act = () =>
            fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, connection, transaction, innerCt) =>
                {
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                    (await _EnqueueAsync(unitOfWork.Jobs, "rolled-back", "rollback-key", innerCt))
                        .Should()
                        .NotBeEmpty();
                    throw sentinel;
                },
                ct
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
        (await _ReservationKeysAsync(host, ct))
            .Should()
            .BeEmpty("a rolled-back coordinated enqueue must discard its reservation");

        // Re-enqueue on the SAME database (no reset) to prove the reservation table is truly empty.
        var recreated = await _EnqueueAsync(host.Scheduler, "recreated", "rollback-key", ct);
        recreated.Should().NotBeEmpty();
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1, "only the recreated job exists");
    }

    [Fact]
    public virtual async Task sweep_deletes_expired_reservations_and_keeps_live_ones()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("idem-sweep", cancellationToken: ct);
        var manager = host.Services.GetRequiredService<IInternalJobManager>();
        await _EnqueueAsync(host.Scheduler, "a", "sweep-expired", ct);
        var live = await _EnqueueAsync(host.Scheduler, "b", "sweep-live", ct);
        await _BackdateReservationAsync(host, "sweep-expired", ct);

        // The host's own fallback sweep may get there first, so assert the remaining keys rather than the count.
        await manager.DeleteExpiredIdempotencyReservationsAsync(ct);

        (await _ReservationKeysAsync(host, ct)).Should().Equal("sweep-live");
        var repeat = await _EnqueueAsync(host.Scheduler, "b-again", "sweep-live", ct);
        repeat.Should().Be(live, "the sweep left the live reservation in force");
        (await manager.DeleteExpiredIdempotencyReservationsAsync(ct)).Should().Be(0);
    }

    [Fact]
    public virtual async Task coordinated_and_autonomous_idempotent_enqueue_reject_keyed_metadata_and_protected_parents()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("idem-guards", cancellationToken: ct);
        var store = host.Persistence;
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();

        var keyed = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ScheduledAt = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        var keyedScheduled = await store.ScheduleKeyedTimeJobAsync(
            new JobKey("guarded-parent-key"),
            keyed,
            cancellationToken: ct
        );
        keyedScheduled.Disposition.Should().Be(JobScheduleDisposition.Created);
        var storedKeyed = (await store.GetTimeJobByIdAsync(keyedScheduled.RunId!.Value, ct))!;

        var wfRoot = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ScheduledAt = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        var wfCompletion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = new DateTimeOffset(2035, 1, 1, 1, 0, 0, TimeSpan.Zero),
        };
        await using (var prep = await dbFactory.CreateDbContextAsync(ct))
        {
            prep.Entry(wfRoot).Property(x => x.WorkflowId).CurrentValue = wfRoot.Id;
            prep.Entry(wfCompletion).Property(x => x.WorkflowId).CurrentValue = wfRoot.Id;
        }

        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfRoot.Id,
                Name = "guarded-wf",
                RootFunction = wfRoot.Function,
                Status = JobWorkflowStatus.Running,
            },
            wfRoot,
            wfCompletion,
            [],
            deadlineDuration: null,
            seeder: null,
            ct
        );

        var fanOut = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ScheduledAt = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Children =
            [
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                    RunCondition = RunCondition.OnSuccess,
                    JoinPolicy = JoinPolicy.AllSucceeded,
                },
            ],
        };
        var joinId = fanOut.Children.Single().Id;
        await store.AddTimeJobsAsync([fanOut], ct);

        // 1. Coordinated UoW idempotent enqueue must reject a job carrying keyed metadata.
        var rogueKeyed = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = storedKeyed.Function,
            ScheduledAt = storedKeyed.ScheduledAt,
        };
        await using (var prep = await dbFactory.CreateDbContextAsync(ct))
        {
            prep.Entry(rogueKeyed).Property(x => x.BusinessKey).CurrentValue = "rogue-business-key";
            prep.Entry(rogueKeyed).Property(x => x.IntentFingerprint).CurrentValue = storedKeyed.IntentFingerprint;
            prep.Entry(rogueKeyed).Property(x => x.FingerprintAlgorithm).CurrentValue =
                storedKeyed.FingerprintAlgorithm;
            prep.Entry(rogueKeyed).Property(x => x.Generation).CurrentValue = 1L;
            prep.Entry(rogueKeyed).Property(x => x.IsCurrentGeneration).CurrentValue = true;
        }

        var keyedMetaAct = () =>
            fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, _, _, innerCt) =>
                {
                    _ = await unitOfWork.TimeJobs.AddIdempotentAsync(rogueKeyed, "uow-keyed-meta", _Ttl, innerCt);
                },
                ct
            );
        await keyedMetaAct
            .Should()
            .ThrowAsync<InvalidOperationException>("coordinated idempotent enqueue must reject keyed metadata");

        // 2. Autonomous and coordinated idempotent enqueue must reject attaching under keyed, workflow, or fan-out parents.
        foreach (
            var (label, parentId) in new[] { ("keyed", storedKeyed.Id), ("workflow", wfRoot.Id), ("fanout", joinId) }
        )
        {
            var autonomousChild = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                RunCondition = RunCondition.OnSuccess,
            };
            await using (var prep = await dbFactory.CreateDbContextAsync(ct))
            {
                prep.Entry(autonomousChild).Property(x => x.ParentId).CurrentValue = parentId;
            }

            var autoAct = () =>
                store.AddIdempotentTimeJobAsync(autonomousChild, $"auto-attach-{label}", _Ttl, seeder: null, ct);
            await autoAct
                .Should()
                .ThrowAsync<InvalidOperationException>($"autonomous idempotent enqueue must reject {label} parent");

            var uowChild = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                RunCondition = RunCondition.OnSuccess,
            };
            await using (var prep = await dbFactory.CreateDbContextAsync(ct))
            {
                prep.Entry(uowChild).Property(x => x.ParentId).CurrentValue = parentId;
            }

            var uowAct = () =>
                fixture.RunCoordinatedTransactionAsync(
                    host.Services,
                    async (_, unitOfWork, _, _, innerCt) =>
                    {
                        var resource = (IRelationalUnitOfWorkResource)unitOfWork.Resource!;
                        _ = await ((ICoordinatedJobWriter)store).WriteIdempotentTimeJobAsync(
                            uowChild,
                            $"uow-attach-{label}",
                            _Ttl,
                            seeder: null,
                            resource,
                            innerCt
                        );
                    },
                    ct
                );
            await uowAct
                .Should()
                .ThrowAsync<InvalidOperationException>($"coordinated idempotent enqueue must reject {label} parent");
        }
    }

    private static JobOptions _Options(string key, string? tenantId = null) =>
        new()
        {
            IdempotencyKey = key,
            IdempotencyTtl = _Ttl,
            TenantId = tenantId,
        };

    private static Task<Guid> _EnqueueAsync(
        IJobScheduler scheduler,
        string value,
        string key,
        CancellationToken cancellationToken
    ) => _EnqueueAsync(scheduler, value, key, tenantId: null, cancellationToken);

    private static Task<Guid> _EnqueueAsync(
        IJobScheduler scheduler,
        string value,
        string key,
        string? tenantId,
        CancellationToken cancellationToken
    ) =>
        scheduler.EnqueueAsync(
            new CoordinatedFacadeRequest(Guid.NewGuid(), value),
            _Options(key, tenantId),
            cancellationToken
        );

    private static Task<Guid> _EnqueueAsync(
        UnitOfWorkJobs jobs,
        string value,
        string key,
        CancellationToken cancellationToken
    ) =>
        jobs.EnqueueAsync(
            new CoordinatedFacadeRequest(Guid.NewGuid(), value),
            _Options(key, tenantId: null),
            cancellationToken
        );

    private static async Task<string[]> _ReservationKeysAsync(StartedJobsHost host, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct);

        return await db.Set<JobIdempotencyReservationEntity>()
            .AsNoTracking()
            .Select(row => row.IdempotencyKey)
            .OrderBy(key => key)
            .ToArrayAsync(ct);
    }

    private static async Task _BackdateReservationAsync(
        StartedJobsHost host,
        string idempotencyKey,
        CancellationToken ct
    )
    {
        await using var db = await host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct);

        const string function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName;
        var reservation = await db.Set<JobIdempotencyReservationEntity>()
            .SingleAsync(
                row =>
                    string.Equals(row.IdempotencyKey, idempotencyKey, StringComparison.Ordinal)
                    && string.Equals(row.Function, function, StringComparison.Ordinal),
                ct
            );

        reservation.ExpiresAt = FixedInstants.LongPast;
        await db.SaveChangesAsync(ct);
    }
}
