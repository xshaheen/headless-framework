// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-provider conformance for Jobs tenant propagation: schedule-time capture (explicit, ambient, options, chain),
/// atomic persistence and rollback, pickup projection after lease timeout, and tenant preservation across updates.
/// </summary>
public abstract class JobsTenancyConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public virtual async Task enqueue_persists_explicit_tenants(bool coordinated, bool batch)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "node-a",
            createProbeTable: coordinated,
            cancellationToken: ct
        );
        List<TimeJobEntity> jobs = batch
            ? [_TenantTimeJob("tenant-a"), _TenantTimeJob("tenant-b")]
            : [_TenantTimeJob("tenant-a")];

        async Task enqueueAsync(
            Func<TimeJobEntity, CancellationToken, Task<TimeJobEntity>> add,
            Func<List<TimeJobEntity>, CancellationToken, Task<List<TimeJobEntity>>> addBatch,
            CancellationToken innerCt
        )
        {
            if (batch)
            {
                (await addBatch(jobs, innerCt)).Should().HaveCount(2);
            }
            else
            {
                (await add(jobs[0], innerCt)).Should().NotBeNull();
            }
        }

        if (coordinated)
        {
            await fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, connection, transaction, innerCt) =>
                {
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                    var timeJobs = unitOfWork.TimeJobs<TimeJobEntity>();
                    await enqueueAsync(timeJobs.AddAsync, timeJobs.AddBatchAsync, innerCt);
                },
                ct
            );
            (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
        }
        else
        {
            await enqueueAsync(host.TimeJobs.AddAsync, host.TimeJobs.AddBatchAsync, ct);
        }

        (await fixture.CountTimeJobsAsync(ct)).Should().Be(jobs.Count);
        foreach (var job in jobs)
        {
            (await fixture.ReadTimeJobTenantAsync(job.Id, ct)).Should().Be(job.TenantId);
        }
    }

    [Fact]
    public virtual async Task coordinated_scheduler_enqueue_persists_options_tenant()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "node-a",
            createProbeTable: true,
            cancellationToken: ct
        );
        var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "tenant scheduler");
        var options = new JobOptions { TenantId = "tenant-a" };
        var scheduledId = Guid.Empty;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                scheduledId = await unitOfWork.Jobs.EnqueueAsync(request, options, innerCt);
                scheduledId.Should().NotBeEmpty();
            },
            ct
        );

        (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
        (await fixture.ReadTimeJobTenantAsync(scheduledId, ct)).Should().Be("tenant-a");
    }

    [Fact]
    public virtual async Task coordinated_ambient_enqueue_captures_and_persists_tenant()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        await using var host = new StartedJobsHost(
            fixture.BuildTenantPropagationEnqueueHost("tenant-ambient-a"),
            started: false
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host.Host, ct);
        await fixture.CreateProbeTableAsync(ct);
        await host.Host.StartAsync(ct);
        host.MarkStarted();

        var currentTenant = host.Services.GetRequiredService<ICurrentTenant>();
        var job = _TenantTimeJob(tenantId: null);

        using (currentTenant.Change("tenant-ambient"))
        {
            await fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, connection, transaction, innerCt) =>
                {
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                    (await unitOfWork.TimeJobs<TimeJobEntity>().AddAsync(job, innerCt)).Should().NotBeNull();
                },
                ct
            );
        }

        (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(1);
        (await fixture.ReadTimeJobTenantAsync(job.Id, ct)).Should().Be("tenant-ambient");
    }

    // Regression guard: a timed-out row re-materialized through the EF pickup projection must carry TenantId.
    [Fact]
    public virtual async Task pickup_after_lease_timeout_rematerializes_tenant()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("pickup-tenant-a", ct);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "pickup-tenant",
            TenantId = "tenant-a",
            ScheduledAt = FixedInstants.LongPast,
        };
        await host.Persistence.AddTimeJobsAsync([job], ct);

        var claimed = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        claimed.Should().ContainSingle().Which.TenantId.Should().Be("tenant-a");
    }

    [Fact]
    public virtual async Task chain_descendants_persist_resolved_tenants()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("node-a", cancellationToken: ct);
        var inheritingChild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
            RunCondition = RunCondition.OnSuccess,
        };
        var explicitChild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
            TenantId = "tenant-b",
            RunCondition = RunCondition.OnSuccess,
        };
        var root = _TenantTimeJob("tenant-a");
        root.Children.Add(inheritingChild);
        root.Children.Add(explicitChild);

        (await host.TimeJobs.AddAsync(root, ct)).Should().NotBeNull();

        (await fixture.ReadTimeJobTenantAsync(root.Id, ct)).Should().Be("tenant-a");
        (await fixture.ReadTimeJobTenantAsync(inheritingChild.Id, ct)).Should().Be("tenant-a");
        (await fixture.ReadTimeJobTenantAsync(explicitChild.Id, ct)).Should().Be("tenant-b");
    }

    [Fact]
    public virtual async Task coordinated_rollback_with_tenant_leaves_no_row()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "node-a",
            createProbeTable: true,
            cancellationToken: ct
        );
        var job = _TenantTimeJob("tenant-a");
        var sentinel = new InvalidOperationException("force rollback");

        var act = () =>
            fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, connection, transaction, innerCt) =>
                {
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                    await unitOfWork.TimeJobs<TimeJobEntity>().AddAsync(job, innerCt);

                    throw sentinel;
                },
                ct
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(0);
    }

    // Regression guard: dashboard-style updates that omit TenantId must never downgrade a stored tenant to system scope.
    [Fact]
    public virtual async Task update_preserves_stored_tenant_when_the_payload_omits_it()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("node-a", cancellationToken: ct);
        var job = _TenantTimeJob("tenant-a");
        (await host.TimeJobs.AddAsync(job, ct)).Should().NotBeNull();

        job.TenantId = null;
        job.Description = "edited";
        (await host.TimeJobs.UpdateAsync(job, ct)).Should().NotBeNull();

        (await fixture.ReadTimeJobTenantAsync(job.Id, ct)).Should().Be("tenant-a");
    }

    private static TimeJobEntity _TenantTimeJob(string? tenantId) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Description = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Request = [],
            TenantId = tenantId,
            // Far-future so the deferred immediate-dispatch branch never runs — keeps the assertion on row presence.
            ScheduledAt = FixedInstants.FarFuture,
        };
}
