// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-provider conformance for <see cref="IJobInspector" />, its enlisted form on a unit of work, and payload
/// erasure through <see cref="IJobScheduler.ErasePayloadsAsync" />.
/// </summary>
public abstract class JobInspectorConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Tenant = "t1";
    private const string _OtherTenant = "t2";

    // More identifiers than SQL Server accepts as separate parameters on one command.
    private const int _ManyIds = 2_500;

    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task get_run_returns_the_stored_run_or_null()
    {
        await using var host = await _StartAsync();
        var job = _Job(JobStatus.Succeeded, _Tenant, "corr-get");
        await _SeedAsync(host, job);
        var inspector = _Inspector(host);

        var run = await inspector.GetRunAsync(job.Id, AbortToken);

        run.Should().NotBeNull();
        run!.Id.Should().Be(job.Id);
        run.Kind.Should().Be(JobRunKind.TimeJob);
        run.Status.Should().Be(JobStatus.Succeeded);
        run.TenantId.Should().Be(_Tenant);
        run.CorrelationId.Should().Be("corr-get");
        (await inspector.GetRunAsync(Guid.NewGuid(), AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task list_runs_pages_by_keyset_and_binds_the_cursor_to_its_tenant_filter()
    {
        await using var host = await _StartAsync();
        TimeJobEntity[] own =
        [
            _Job(JobStatus.Idle, _Tenant),
            _Job(JobStatus.Succeeded, _Tenant),
            _Job(JobStatus.Failed, _Tenant),
        ];
        await _SeedAsync(host, [.. own, _Job(JobStatus.Idle, _OtherTenant), _Job(JobStatus.Idle, tenantId: null)]);
        var inspector = _Inspector(host);
        var query = new JobRunQuery { Tenant = JobTenantFilter.Of(_Tenant) };

        var first = await inspector.ListRunsAsync(query, pageSize: 2, cancellationToken: AbortToken);
        first.Runs.Should().HaveCount(2);
        first.Next.Should().NotBeNull();
        var second = await inspector.ListRunsAsync(query, first.Next, pageSize: 2, AbortToken);

        second.Runs.Should().ContainSingle();
        second.Next.Should().BeNull();
        first.Runs.Concat(second.Runs).Select(run => run.Id).Should().BeEquivalentTo(own.Select(job => job.Id));

        foreach (var other in new[] { JobTenantFilter.Of(_OtherTenant), JobTenantFilter.Any, JobTenantFilter.System })
        {
            var reuse = () =>
                inspector.ListRunsAsync(query with { Tenant = other }, first.Next, pageSize: 2, AbortToken);
            await reuse.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public virtual async Task count_runs_stops_at_its_cap()
    {
        await using var host = await _StartAsync();
        await _SeedAsync(
            host,
            _Job(JobStatus.Idle, _Tenant),
            _Job(JobStatus.Idle, _Tenant),
            _Job(JobStatus.Idle, _Tenant),
            _Job(JobStatus.Idle, _OtherTenant)
        );
        var inspector = _Inspector(host);
        var query = new JobRunQuery { Tenant = JobTenantFilter.Of(_Tenant) };

        (await inspector.CountRunsAsync(query, cancellationToken: AbortToken))
            .Should()
            .Be(new JobRunCount(3, Capped: false));
        (await inspector.CountRunsAsync(query, cap: 2, AbortToken)).Should().Be(new JobRunCount(2, Capped: true));
    }

    [Fact]
    public virtual async Task an_ambient_tenant_confines_every_read()
    {
        await using var host = await _StartAsync();
        var own = _Job(JobStatus.Idle, _Tenant, "corr-own");
        var other = _Job(JobStatus.Idle, _OtherTenant, "corr-other");
        var system = _Job(JobStatus.Idle, tenantId: null, "corr-system");
        await _SeedAsync(host, own, other, system);
        var inspector = _Inspector(host);
        Guid[] ids = [own.Id, other.Id, system.Id];
        string[] correlations = ["corr-own", "corr-other", "corr-system"];

        using var ambient = _CurrentTenant(host).Change(_Tenant);

        foreach (var filter in new[] { null, JobTenantFilter.Of(_Tenant) })
        {
            var query = new JobRunQuery { Tenant = filter };
            (await inspector.ListRunsAsync(query, cancellationToken: AbortToken))
                .Runs.Select(run => run.Id)
                .Should()
                .Equal(own.Id);
            (await inspector.CountRunsAsync(query, cancellationToken: AbortToken)).Count.Should().Be(1);
            (await inspector.GetLiveJobIdsAsync(ids, filter, AbortToken)).Should().BeEquivalentTo([own.Id]);
            (await inspector.GetLiveCorrelationIdsAsync(correlations, filter, AbortToken))
                .Should()
                .BeEquivalentTo("corr-own");
        }

        (await inspector.GetRunAsync(own.Id, AbortToken)).Should().NotBeNull();
        (await inspector.GetRunAsync(other.Id, AbortToken)).Should().BeNull();
        (await inspector.GetRunAsync(system.Id, AbortToken)).Should().BeNull();

        foreach (var filter in new[] { JobTenantFilter.Any, JobTenantFilter.System, JobTenantFilter.Of(_OtherTenant) })
        {
            var query = new JobRunQuery { Tenant = filter };
            Func<Task>[] reads =
            [
                async () => _ = await inspector.ListRunsAsync(query, cancellationToken: AbortToken),
                async () => _ = await inspector.CountRunsAsync(query, cancellationToken: AbortToken),
                async () => _ = await inspector.GetLiveJobIdsAsync(ids, filter, AbortToken),
                async () => _ = await inspector.GetLiveCorrelationIdsAsync(correlations, filter, AbortToken),
            ];

            foreach (var read in reads)
            {
                await read.Should().ThrowAsync<InvalidOperationException>();
            }
        }
    }

    [Fact]
    public virtual async Task outside_an_ambient_tenant_an_explicit_filter_selects_one_tenant()
    {
        await using var host = await _StartAsync();
        var own = _Job(JobStatus.Idle, _Tenant);
        var other = _Job(JobStatus.Idle, _OtherTenant);
        var system = _Job(JobStatus.Idle, tenantId: null);
        await _SeedAsync(host, own, other, system);
        var inspector = _Inspector(host);
        Guid[] ids = [own.Id, other.Id, system.Id];

        (await listAsync(JobTenantFilter.Of(_OtherTenant))).Should().Equal(other.Id);
        (await listAsync(JobTenantFilter.System)).Should().Equal(system.Id);
        (await listAsync(JobTenantFilter.Any)).Should().BeEquivalentTo(ids);
        (await inspector.GetLiveJobIdsAsync(ids, JobTenantFilter.System, AbortToken))
            .Should()
            .BeEquivalentTo([system.Id]);
        (await inspector.GetLiveJobIdsAsync(ids, AbortToken)).Should().BeEquivalentTo(ids);

        async Task<List<Guid>> listAsync(JobTenantFilter filter)
        {
            var page = await inspector.ListRunsAsync(
                new JobRunQuery { Tenant = filter },
                cancellationToken: AbortToken
            );

            return [.. page.Runs.Select(run => run.Id)];
        }
    }

    [Fact]
    public virtual async Task live_reads_return_only_unfinished_visible_runs()
    {
        await using var host = await _StartAsync();
        var jobs = Enum.GetValues<JobStatus>().Select(status => _Job(status, _Tenant, $"corr-{status}")).ToArray();
        var completion = _Job(JobStatus.Idle, _Tenant, "corr-completion");
        completion.Function = JobContract.WorkflowCompletionFunction;
        await _SeedAsync(host, [.. jobs, completion]);
        var inspector = _Inspector(host);
        var live = jobs.Where(job => job.Status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress)
            .ToArray();
        live.Should().HaveCount(3);

        (await inspector.GetLiveJobIdsAsync([.. jobs.Select(job => job.Id), completion.Id], AbortToken))
            .Should()
            .BeEquivalentTo(live.Select(job => job.Id));
        (
            await inspector.GetLiveCorrelationIdsAsync(
                [.. jobs.Select(job => job.CorrelationId!), "corr-completion"],
                AbortToken
            )
        )
            .Should()
            .BeEquivalentTo(live.Select(job => job.CorrelationId));
        (await inspector.GetLiveJobIdsAsync([], AbortToken)).Should().BeEmpty();
        (await inspector.GetLiveCorrelationIdsAsync([], AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task live_correlation_ids_compare_ordinally()
    {
        await using var host = await _StartAsync();
        await _SeedAsync(
            host,
            _Job(JobStatus.Idle, _Tenant, "Corr-A"),
            _Job(JobStatus.Succeeded, _Tenant, "corr-a"),
            _Job(JobStatus.Idle, _Tenant, "Corr-B"),
            _Job(JobStatus.Idle, _Tenant, "corr-b"),
            _Job(JobStatus.Idle, _Tenant, "corr-c")
        );
        var inspector = _Inspector(host);

        (await inspector.GetLiveCorrelationIdsAsync(["Corr-A", "corr-a"], AbortToken))
            .Should()
            .BeEquivalentTo("Corr-A");
        (await inspector.GetLiveCorrelationIdsAsync(["Corr-B", "corr-b", "CORR-B"], AbortToken))
            .Should()
            .BeEquivalentTo("Corr-B", "corr-b");
        // SQL Server's own equality ignores trailing spaces.
        (await inspector.GetLiveCorrelationIdsAsync(["corr-c "], AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task live_reads_accept_more_identifiers_than_one_command_binds()
    {
        await using var host = await _StartAsync();
        var first = _Job(JobStatus.Idle, _Tenant, "corr-first");
        var last = _Job(JobStatus.Queued, _Tenant, "corr-last");
        await _SeedAsync(host, first, last);
        var inspector = _Inspector(host);
        var unknown = Enumerable.Range(0, _ManyIds).Select(_ => Guid.NewGuid()).ToList();

        (await inspector.GetLiveJobIdsAsync([first.Id, .. unknown, last.Id], AbortToken))
            .Should()
            .BeEquivalentTo([first.Id, last.Id]);
        (
            await inspector.GetLiveCorrelationIdsAsync(
                ["corr-first", .. unknown.Select(id => id.ToString()), "corr-last"],
                AbortToken
            )
        )
            .Should()
            .BeEquivalentTo("corr-first", "corr-last");
    }

    [Fact]
    public virtual async Task live_and_single_run_reads_cover_cron_occurrences()
    {
        await using var host = await _StartAsync();
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Expression = "0 0 0 1 1 *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        CronJobOccurrenceEntity Occurrence(JobStatus status, string correlationId, int day) =>
            new()
            {
                Id = Guid.NewGuid(),
                CronJobId = definition.Id,
                Function = definition.Function,
                Status = status,
                CorrelationId = correlationId,
                ScheduledAt = FixedInstants.FarFuture.AddDays(day),
                CreatedAt = FixedInstants.LongPast,
                UpdatedAt = FixedInstants.LongPast,
            };
        var waiting = Occurrence(JobStatus.Idle, "occurrence-live", 0);
        var done = Occurrence(JobStatus.Succeeded, "occurrence-done", 1);

        await using (var db = JobsTestDb.For(host.Services))
        {
            db.Set<CronJobEntity>().Add(definition);
            db.Set<CronJobOccurrenceEntity>().AddRange(waiting, done);
            await db.SaveChangesAsync(AbortToken);
        }

        var inspector = _Inspector(host);

        (await inspector.GetLiveJobIdsAsync([waiting.Id, done.Id], AbortToken)).Should().BeEquivalentTo([waiting.Id]);
        (await inspector.GetLiveCorrelationIdsAsync(["occurrence-live", "occurrence-done"], AbortToken))
            .Should()
            .BeEquivalentTo("occurrence-live");
        (await inspector.GetRunAsync(done.Id, AbortToken))!.Kind.Should().Be(JobRunKind.CronJobOccurrence);
        // Occurrences belong to no tenant.
        (await inspector.GetLiveJobIdsAsync([waiting.Id], JobTenantFilter.Of(_Tenant), AbortToken)).Should().BeEmpty();
        (await inspector.GetLiveJobIdsAsync([waiting.Id], JobTenantFilter.System, AbortToken))
            .Should()
            .BeEquivalentTo([waiting.Id]);
    }

    [Fact]
    public virtual async Task erase_payloads_clears_every_surface_of_finished_runs_only()
    {
        await using var host = await _StartAsync();
        var seed = await _SeedPayloadsAsync(host);

        var tooEarly = await host.Scheduler.ErasePayloadsAsync(
            new JobPayloadErasureQuery { CompletedBefore = FixedInstants.LongPast },
            AbortToken
        );
        tooEarly.Should().Be(new JobPayloadErasureResult());

        var result = await host.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);

        result
            .Should()
            .Be(
                new JobPayloadErasureResult
                {
                    // The finished standalone job and the finished workflow's step.
                    TimeJobRequestsErased = 2,
                    JobValuesDeleted = 2,
                    CompensationRequestsErased = 1,
                    // The finished workflow's reply and the early reply no wait owns.
                    SignalPayloadsErased = 2,
                }
            );

        await using var db = JobsTestDb.For(host.Services);
        var jobs = await db.Set<TimeJobEntity>().ToDictionaryAsync(job => job.Id, AbortToken);
        jobs[seed.Finished.Id].Request.Should().BeNull();
        jobs[seed.FinishedStep.Id].Request.Should().BeNull();
        jobs[seed.Active.Id].Request.Should().NotBeNull();
        jobs[seed.Leased.Id].Request.Should().NotBeNull();
        jobs[seed.CompensatingStep.Id].Request.Should().NotBeNull();
        // Erasure must not move a row past a retention cutoff.
        jobs[seed.Finished.Id].UpdatedAt.Should().Be(FixedInstants.LongPast.AddDays(1));
        jobs[seed.FinishedStep.Id].UpdatedAt.Should().Be(FixedInstants.LongPast.AddDays(1));

        var values = await db.Set<JobValueEntity>().ToListAsync(AbortToken);
        values.Select(value => value.OwnerId).Should().BeEquivalentTo([seed.Active.Id, seed.CompensatingStep.Id]);

        var descriptors = await db.Set<JobCompensationDescriptorEntity>()
            .ToDictionaryAsync(descriptor => descriptor.StepId, AbortToken);
        descriptors[seed.FinishedStep.Id].Request.Should().BeNull();
        descriptors[seed.CompensatingStep.Id].Request.Should().NotBeNull();

        var replies = await db.Set<JobSignalKeyEntity>().ToDictionaryAsync(reply => reply.Occurrence, AbortToken);
        replies.Should().NotContainKey("early", "an unmatched reply is removed whole");
        replies["finished"].PendingPayload.Should().BeNull();
        replies["compensating"].PendingPayload.Should().NotBeNull();

        (await host.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken))
            .Should()
            .Be(new JobPayloadErasureResult());
    }

    [Fact]
    public virtual async Task erase_payloads_stays_inside_the_ambient_tenant()
    {
        await using var host = await _StartAsync();
        var own = _Payload(JobStatus.Succeeded, _Tenant);
        var other = _Payload(JobStatus.Succeeded, _OtherTenant);
        var system = _Payload(JobStatus.Succeeded, tenantId: null);
        await _SeedAsync(host, own, other, system);

        using (_CurrentTenant(host).Change(_Tenant))
        {
            foreach (
                var filter in new[] { JobTenantFilter.Any, JobTenantFilter.System, JobTenantFilter.Of(_OtherTenant) }
            )
            {
                var erase = () =>
                    host.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery { Tenant = filter }, AbortToken);
                await erase.Should().ThrowAsync<InvalidOperationException>();
            }

            // Naming another tenant's run selects nothing.
            (
                await host.Scheduler.ErasePayloadsAsync(
                    new JobPayloadErasureQuery { JobIds = [other.Id, system.Id] },
                    AbortToken
                )
            )
                .TotalAffected.Should()
                .Be(0);
            (await host.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken))
                .TimeJobRequestsErased.Should()
                .Be(1);
        }

        await using var db = JobsTestDb.For(host.Services);
        var jobs = await db.Set<TimeJobEntity>().ToDictionaryAsync(job => job.Id, AbortToken);
        jobs[own.Id].Request.Should().BeNull();
        jobs[other.Id].Request.Should().NotBeNull();
        jobs[system.Id].Request.Should().NotBeNull();

        (
            await host.Scheduler.ErasePayloadsAsync(
                new JobPayloadErasureQuery { Tenant = JobTenantFilter.Of(_OtherTenant) },
                AbortToken
            )
        )
            .TimeJobRequestsErased.Should()
            .Be(1);
    }

    [Fact]
    public virtual async Task erase_payloads_works_through_bounded_batches()
    {
        await using var host = await _StartAsync();
        await _SeedAsync(
            host,
            _Payload(JobStatus.Succeeded, _Tenant),
            _Payload(JobStatus.Failed, _Tenant),
            _Payload(JobStatus.Cancelled, _Tenant),
            _Payload(JobStatus.Skipped, _Tenant),
            _Payload(JobStatus.DueDone, _Tenant)
        );
        var query = new JobPayloadErasureQuery { BatchSize = 2 };
        List<(int Erased, bool HasMore)> batches = [];

        for (var call = 0; call < 3; call++)
        {
            var result = await host.Scheduler.ErasePayloadsAsync(query, AbortToken);
            batches.Add((result.TimeJobRequestsErased, result.HasMore));
        }

        batches.Should().Equal((2, true), (2, true), (1, false));
    }

    [Fact]
    public virtual async Task an_enlisted_inspector_reads_the_units_uncommitted_runs()
    {
        await using var host = await _StartAsync();
        var committed = _Job(JobStatus.Idle, _Tenant);
        var other = _Job(JobStatus.Idle, _OtherTenant);
        await _SeedAsync(host, committed, other);
        var autonomous = _Inspector(host);
        var enlisted = Guid.Empty;
        await using var connection = host.CreateStoreConnection();
        await connection.OpenAsync(AbortToken);

        using var ambient = _CurrentTenant(host).Change(_Tenant);
#pragma warning disable CA2025 // False positive: the unit is awaited below, before the connection's scope ends.
        var operation = () =>
            fixture.RunUnitAsync(
                host.Services,
                connection,
                async (unit, _, _, ct) =>
                {
                    enlisted = await unit.Jobs.EnqueueAsync(
                        new CoordinatedFacadeRequest(Guid.NewGuid(), "read"),
                        new JobOptions { CorrelationId = "corr-unit" },
                        ct
                    );
                    var inspector = unit.JobInspector;

                    (await inspector.GetLiveCorrelationIdsAsync(["corr-unit", "corr-missing"], ct))
                        .Should()
                        .BeEquivalentTo("corr-unit");

                    (await inspector.GetRunAsync(enlisted, ct))!.TenantId.Should().Be(_Tenant);
                    (await inspector.ListRunsAsync(new JobRunQuery(), cancellationToken: ct))
                        .Runs.Select(run => run.Id)
                        .Should()
                        .BeEquivalentTo([committed.Id, enlisted]);
                    (await inspector.CountRunsAsync(new JobRunQuery(), cancellationToken: ct)).Count.Should().Be(2);
                    (await inspector.GetLiveJobIdsAsync([enlisted, other.Id], ct)).Should().BeEquivalentTo([enlisted]);

                    // A read outside the unit neither waits for it nor sees what it has not committed.
                    (await autonomous.ListRunsAsync(new JobRunQuery(), cancellationToken: ct))
                        .Runs.Select(run => run.Id)
                        .Should()
                        .Equal(committed.Id);
                    (await autonomous.CountRunsAsync(new JobRunQuery(), cancellationToken: ct)).Count.Should().Be(1);

                    throw new InspectorRollbackException();
                },
                AbortToken,
                IsolationLevel.RepeatableRead
            );
#pragma warning restore CA2025

        await operation.Should().ThrowAsync<InspectorRollbackException>();

        enlisted.Should().NotBeEmpty();
        (await autonomous.GetRunAsync(enlisted, AbortToken)).Should().BeNull();
        (await autonomous.CountRunsAsync(new JobRunQuery(), cancellationToken: AbortToken)).Count.Should().Be(1);
    }

    [Fact]
    public virtual async Task an_enlisted_inspector_refuses_a_unit_it_cannot_read_through()
    {
        await using var host = await _StartAsync();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var id = Guid.NewGuid();

        await factory.RunAsync(
            async (unit, ct) =>
            {
                var read = async () => await unit.JobInspector.GetRunAsync(id, ct);
                await read.Should().ThrowAsync<InvalidOperationException>();
            },
            AbortToken
        );

        IUnitOfWork? ended = null;
        await using (var connection = host.CreateStoreConnection())
        {
            await connection.OpenAsync(AbortToken);
            await fixture.RunUnitAsync(
                host.Services,
                connection,
                (unit, _, _, _) =>
                {
                    ended = unit;

                    return Task.CompletedTask;
                },
                AbortToken
            );
        }

        var afterEnd = async () => await ended!.JobInspector.GetRunAsync(id, AbortToken);
        await afterEnd.Should().ThrowAsync<InvalidOperationException>();

        await using var elsewhere = fixture.CreateOtherDatabaseConnection();
        await elsewhere.OpenAsync(AbortToken);
        await fixture.RunUnitAsync(
            host.Services,
            elsewhere,
            async (unit, _, _, ct) =>
            {
                var read = async () => await unit.JobInspector.GetRunAsync(id, ct);
                await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another database*");
            },
            AbortToken
        );
    }

    /// <summary>
    /// A member whose workflow finishes after the batch locked its instances is left for the next call: without the
    /// instance lock nothing stops a reopen while its payloads are erased.
    /// </summary>
    protected async Task VerifyErasureLeavesAMemberWhoseInstanceItDidNotLockAsync()
    {
        var holder = new HeldMemberLease();
        await using var host = await StartInspectorHostAsync(holder);
        var workflow = _Workflow(JobWorkflowStatus.Succeeded);
        var step = _Payload(JobStatus.Succeeded, _Tenant);
        step.WorkflowId = workflow.Id;
        var sibling = _Job(JobStatus.Succeeded, _Tenant);
        sibling.WorkflowId = workflow.Id;
        await using (var db = JobsTestDb.For(host.Services))
        {
            db.Add(workflow);
            await db.SaveChangesAsync(AbortToken);
        }

        await _SeedAsync(host, step, sibling);
        // A node holds the sibling while the instances are locked, and lets it go before the jobs are.
        holder.Arm(
            () => _SetLeaseStateAsync(sibling.Id, RowLeaseState.Active),
            () => _SetLeaseStateAsync(sibling.Id, RowLeaseState.Idle)
        );

        var raced = await host.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);
        var next = await host.Scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);

        holder.Fired.Should().BeTrue();
        raced.TimeJobRequestsErased.Should().Be(0);
        raced.HasMore.Should().BeTrue();
        next.TimeJobRequestsErased.Should().Be(1);
        next.HasMore.Should().BeFalse();
    }

    private Task _SetLeaseStateAsync(Guid jobId, RowLeaseState state)
    {
        var expires = state == RowLeaseState.Active ? fixture.UtcNowOffsetSqlExpression(300) : "NULL";

        return fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseState\" = {(int)state}, \"LeaseExpiresAt\" = {expires}, \"LeaseHolder\" = 'node-a@1' WHERE \"Id\" = @id;",
            AbortToken,
            ("@id", jobId)
        );
    }

    /// <summary>Resets the store and starts a host whose ambient tenant the test drives.</summary>
    protected async Task<StartedJobsHost> StartInspectorHostAsync(JobsCommandInterceptor interceptor)
    {
        await fixture.ResetDatabaseAsync(AbortToken);

        return await _StartAsync(fixture.BuildCoordinatedEnqueueHost("node-inspector", interceptor: interceptor));
    }

    private async Task<StartedJobsHost> _StartAsync()
    {
        await fixture.ResetDatabaseAsync(AbortToken);

        return await _StartAsync(fixture.BuildTenantPropagationEnqueueHost("node-inspector"));
    }

    private async Task<StartedJobsHost> _StartAsync(Microsoft.Extensions.Hosting.IHost built)
    {
        var host = new StartedJobsHost(built, started: false);
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host.Host, AbortToken);
        await host.Host.StartAsync(AbortToken);
        host.MarkStarted();

        return host;
    }

    private static IJobInspector _Inspector(StartedJobsHost host) => host.Services.GetRequiredService<IJobInspector>();

    private static ICurrentTenant _CurrentTenant(StartedJobsHost host) =>
        host.Services.GetRequiredService<ICurrentTenant>();

    // Due far ahead, so no scheduler of the host claims a row a test left claimable.
    private static TimeJobEntity _Job(JobStatus status, string? tenantId, string? correlationId = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Status = status,
            TenantId = tenantId,
            CorrelationId = correlationId,
            ScheduledAt = FixedInstants.FarFuture,
            CreatedAt = FixedInstants.LongPast,
            UpdatedAt = FixedInstants.LongPast.AddDays(1),
            ExecutedAt = status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress
                ? null
                : FixedInstants.LongPast.AddDays(1),
        };

    private static TimeJobEntity _Payload(JobStatus status, string? tenantId)
    {
        var job = _Job(status, tenantId);
        job.Request = [1, 2, 3];

        return job;
    }

    private async Task _SeedAsync(StartedJobsHost host, params TimeJobEntity[] jobs)
    {
        await using var db = JobsTestDb.For(host.Services);
        db.Set<TimeJobEntity>().AddRange(jobs);
        await db.SaveChangesAsync(AbortToken);
    }

    private async Task<PayloadSeed> _SeedPayloadsAsync(StartedJobsHost host)
    {
        var finishedWorkflow = _Workflow(JobWorkflowStatus.Succeeded);
        var compensatingWorkflow = _Workflow(JobWorkflowStatus.Compensating);
        await using var db = JobsTestDb.For(host.Services);
        db.AddRange(finishedWorkflow, compensatingWorkflow);
        await db.SaveChangesAsync(AbortToken);

        var finished = _Payload(JobStatus.Succeeded, _Tenant);
        var active = _Payload(JobStatus.Idle, _Tenant);
        // A node still holds this finished row, so it may still be reading the request.
        var leased = _Payload(JobStatus.Succeeded, _Tenant);
        leased.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, FixedInstants.FarFuture, "node-a@1", 0);
        var finishedStep = _Payload(JobStatus.Succeeded, _Tenant);
        finishedStep.WorkflowId = finishedWorkflow.Id;
        var compensatingStep = _Payload(JobStatus.Succeeded, _Tenant);
        compensatingStep.WorkflowId = compensatingWorkflow.Id;
        db.Set<TimeJobEntity>().AddRange(finished, active, leased, finishedStep, compensatingStep);
        await db.SaveChangesAsync(AbortToken);

        db.AddRange(
            _Value(finished.Id),
            _Value(active.Id),
            _Value(finishedStep.Id),
            _Value(compensatingStep.Id),
            _Descriptor(finishedWorkflow.Id, finishedStep.Id),
            _Descriptor(compensatingWorkflow.Id, compensatingStep.Id),
            _Reply("finished", finishedWorkflow.Id, finishedStep.Id, JobSignalKeyState.Consumed),
            _Reply("compensating", compensatingWorkflow.Id, compensatingStep.Id, JobSignalKeyState.Consumed),
            _Reply("early", workflowId: null, ownerJobId: null, JobSignalKeyState.Unmatched)
        );
        await db.SaveChangesAsync(AbortToken);

        return new PayloadSeed(finished, active, leased, finishedStep, compensatingStep);
    }

    private static JobWorkflowInstanceEntity _Workflow(JobWorkflowStatus status) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "inspector",
            RootFunction = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Status = status,
            TenantId = _Tenant,
            CreatedAt = FixedInstants.LongPast,
            ChangedAt = FixedInstants.LongPast.AddDays(1),
            CompletedAt = status == JobWorkflowStatus.Succeeded ? FixedInstants.LongPast.AddDays(1) : null,
        };

    private static JobValueEntity _Value(Guid ownerId) =>
        new()
        {
            OwnerKind = JobValueOwnerKind.TimeJob,
            OwnerId = ownerId,
            ValueKind = JobValueKind.StepResult,
            Name = "result",
            Version = "v1",
            Payload = [4, 5],
            SavedAt = FixedInstants.LongPast,
        };

    private static JobCompensationDescriptorEntity _Descriptor(Guid workflowId, Guid stepId) =>
        new()
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId,
            StepId = stepId,
            IsStatic = true,
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            OperationKey = $"undo-{stepId:N}",
            Request = [6, 7],
            RequestDigest = "digest",
            RequestPayloadBytes = 2,
            CreatedAt = FixedInstants.LongPast,
        };

    private static JobSignalKeyEntity _Reply(
        string occurrence,
        Guid? workflowId,
        Guid? ownerJobId,
        JobSignalKeyState state
    ) =>
        new()
        {
            ScopeKey = _Tenant,
            SignalName = "inspector.reply",
            Occurrence = occurrence,
            TenantId = _Tenant,
            WorkflowId = workflowId,
            OwnerJobId = ownerJobId,
            State = state,
            PayloadVersion = "v1",
            PayloadDigest = "digest",
            PendingPayload = [8],
            ReceivedAt = FixedInstants.LongPast,
        };

    private sealed record PayloadSeed(
        TimeJobEntity Finished,
        TimeJobEntity Active,
        TimeJobEntity Leased,
        TimeJobEntity FinishedStep,
        TimeJobEntity CompensatingStep
    );

    public sealed class InspectorRollbackException : Exception;

    private sealed class HeldMemberLease : JobsCommandInterceptor
    {
        private Func<Task>? _take;
        private Func<Task>? _release;

        public bool Fired { get; private set; }

        public void Arm(Func<Task> take, Func<Task> release)
        {
            _take = take;
            _release = release;
        }

        public override void CommandExecuting(DbCommand command)
        {
            // The instance lock reads instances as i; the job lock is the one statement that tests r's request.
            if (
                command.CommandText.Contains("SELECT i.", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _take, null) is { } take
            )
            {
                Hold(take);
            }
            else if (
                _take is null
                && command.CommandText.Contains("CASE WHEN r.", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _release, null) is { } release
            )
            {
                Hold(release);
                Fired = true;
            }
        }
    }
}

/// <summary>
/// The inspector scenarios that need keyed scheduling, or a driver seam that observes the store's statements and fails
/// its commits. Only the server providers run them.
/// </summary>
public abstract class JobsServerInspectorConformanceTests<TFixture>(TFixture fixture)
    : JobInspectorConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual async Task find_by_business_key_returns_the_current_generation()
    {
        var recorder = new JobsCommandRecorder();
        await using var host = await StartInspectorHostAsync(recorder);
        var inspector = host.Services.GetRequiredService<IJobInspector>();
        var key = new JobKey("inspector-key");
        var function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName;
        var scope = new JobKeyScope(function, "t1");
        var options = new JobOptions { TenantId = "t1" };
        var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "first");

        (await inspector.FindByBusinessKeyAsync(scope, key, AbortToken)).Should().BeNull();
        var first = await host.Scheduler.ScheduleKeyedAsync(key, request, FixedInstants.FarFuture, options, AbortToken);
        var created = await inspector.FindByBusinessKeyAsync(scope, key, AbortToken);

        created!.RunId.Should().Be(first.RunId!.Value);
        created.Function.Should().Be(function);
        created.BusinessKey.Should().Be("inspector-key");
        created.Generation.Should().Be(1);
        created.Status.Should().Be(JobStatus.Idle);
        created.TenantId.Should().Be("t1");

        var second = await host.Scheduler.ReplaceKeyedAsync(
            key,
            1,
            request with
            {
                Value = "second",
            },
            FixedInstants.FarFuture,
            options,
            AbortToken
        );
        await using (var db = JobsTestDb.For(host.Services))
        {
            await db.Set<TimeJobEntity>()
                .Where(job => job.Id == second.RunId!.Value)
                .ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, JobStatus.Succeeded), AbortToken);
        }

        var finished = await inspector.FindByBusinessKeyAsync(scope, key, AbortToken);
        finished!.RunId.Should().Be(second.RunId!.Value);
        finished.Generation.Should().Be(2);
        finished.Status.Should().Be(JobStatus.Succeeded);
        (await inspector.FindByBusinessKeyAsync(new JobKeyScope(function, "t2"), key, AbortToken)).Should().BeNull();
        (await inspector.FindByBusinessKeyAsync(new JobKeyScope(function), key, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task find_by_business_key_refuses_a_scope_outside_the_ambient_tenant()
    {
        await Fixture.ResetDatabaseAsync(AbortToken);
        await using var host = new StartedJobsHost(
            Fixture.BuildTenantPropagationEnqueueHost("node-inspector"),
            started: false
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host.Host, AbortToken);
        await host.Host.StartAsync(AbortToken);
        host.MarkStarted();
        var inspector = host.Services.GetRequiredService<IJobInspector>();
        var function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName;

        using var ambient = host.Services.GetRequiredService<ICurrentTenant>().Change("t1");

        foreach (var scope in new[] { new JobKeyScope(function, "t2"), new JobKeyScope(function) })
        {
            var find = () => inspector.FindByBusinessKeyAsync(scope, new JobKey("hidden"), AbortToken);
            await find.Should().ThrowAsync<InvalidOperationException>();
        }
    }

    [Fact]
    public virtual async Task an_enlisted_inspector_finds_the_units_uncommitted_keyed_job()
    {
        await using var host = await StartInspectorHostAsync(new JobsCommandRecorder());
        var inspector = host.Services.GetRequiredService<IJobInspector>();
        var key = new JobKey("inspector-unit-key");
        var function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName;
        var scope = new JobKeyScope(function, "t1");
        await using var connection = host.CreateStoreConnection();
        await connection.OpenAsync(AbortToken);

#pragma warning disable CA2025 // False positive: the unit is awaited below, before the connection's scope ends.
        var operation = () =>
            Fixture.RunUnitAsync(
                host.Services,
                connection,
                async (unit, _, _, ct) =>
                {
                    var scheduled = await unit.Jobs.ScheduleKeyedAsync(
                        key,
                        new CoordinatedFacadeRequest(Guid.NewGuid(), "unit"),
                        FixedInstants.FarFuture,
                        new JobOptions { TenantId = "t1" },
                        ct
                    );

                    var found = await unit.JobInspector.FindByBusinessKeyAsync(scope, key, ct);
                    found!.RunId.Should().Be(scheduled.RunId!.Value);

                    throw new InspectorRollbackException();
                },
                AbortToken
            );
#pragma warning restore CA2025

        await operation.Should().ThrowAsync<InspectorRollbackException>();
        (await inspector.FindByBusinessKeyAsync(scope, key, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task list_runs_reads_no_payload_column()
    {
        var recorder = new JobsCommandRecorder();
        await using var host = await StartInspectorHostAsync(recorder);
        await host.Scheduler.EnqueueAsync(new CoordinatedFacadeRequest(Guid.NewGuid(), "blob"), AbortToken);
        var payloadColumn = Fixture.Sql("\"Request\"");
        recorder.Clear();

        var page = await host
            .Services.GetRequiredService<IJobInspector>()
            .ListRunsAsync(new JobRunQuery(), cancellationToken: AbortToken);

        page.Runs.Should().ContainSingle();
        recorder.Statements.Should().NotBeEmpty();
        recorder
            .Statements.Should()
            .NotContain(statement => statement.Contains(payloadColumn, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public virtual Task erase_payloads_leaves_a_member_whose_instance_it_did_not_lock() =>
        VerifyErasureLeavesAMemberWhoseInstanceItDidNotLockAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task a_lost_commit_reply_is_settled_by_reading_the_run(bool committed)
    {
        var fault = new JobsCommitFault(committed, lostReply: true);
        var connections = new JobsConnectionRecorder();
        await using var host = await StartInspectorHostAsync(new JobsCommandInterceptors(connections, fault));
        var id = Guid.Empty;
        await using var faulted = host.CreateStoreConnection();
        await faulted.OpenAsync(AbortToken);
        await Fixture.ArmCommitFaultAsync(fault, AbortToken);
#pragma warning disable CA2025 // False positive: the unit is awaited below, before the connection's scope ends.
        var operation = () =>
            Fixture.RunUnitAsync(
                host.Services,
                faulted,
                async (unit, _, _, ct) =>
                    id = await unit.Jobs.EnqueueAsync(new CoordinatedFacadeRequest(Guid.NewGuid(), "doubt"), ct),
                AbortToken
            );
#pragma warning restore CA2025

        await operation.Should().ThrowAsync<UnitOfWorkInDoubtException>();
        (await Fixture.DisarmCommitFaultAsync(fault, AbortToken)).Should().Be(1);
        connections.Clear();

        var run = await host.Services.GetRequiredService<IJobInspector>().GetRunAsync(id, AbortToken);

        id.Should().NotBeEmpty();
        (run is not null).Should().Be(committed);
        connections.Used.Should().NotBeEmpty().And.NotContain(faulted);
    }
}

/// <summary>Records the connection of every statement the store runs.</summary>
internal sealed class JobsConnectionRecorder : JobsCommandInterceptor
{
    private readonly ConcurrentQueue<DbConnection> _used = new();

    public IReadOnlyList<DbConnection> Used => [.. _used];

    public void Clear() => _used.Clear();

    public override void CommandExecuting(DbCommand command) => _used.Enqueue(command.Connection!);
}
