// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Tests.Inspection;

public sealed class JobInspectorTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 06, 17, 12, 00, 00, TimeSpan.Zero);

    [Fact]
    public async Task should_get_any_run_without_an_ambient_tenant()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var system = _Job();
        var tenant = _Job(tenantId: "t1");
        await store.AddTimeJobsAsync([system, tenant], AbortToken);
        var inspector = provider.GetRequiredService<IJobInspector>();

        (await inspector.GetRunAsync(system.Id, AbortToken))!.Id.Should().Be(system.Id);
        (await inspector.GetRunAsync(tenant.Id, AbortToken))!.TenantId.Should().Be("t1");
        (await inspector.GetRunAsync(Guid.NewGuid(), AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_hide_foreign_and_system_runs_under_an_ambient_tenant()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var own = _Job(tenantId: "t1");
        var foreign = _Job(tenantId: "t2");
        var differentCase = _Job(tenantId: "T1");
        var system = _Job();
        await store.AddTimeJobsAsync([own, foreign, differentCase, system], AbortToken);
        var inspector = provider.GetRequiredService<IJobInspector>();

        using var scope = _Tenant(provider, "t1");

        (await inspector.GetRunAsync(own.Id, AbortToken))!.Id.Should().Be(own.Id);
        (await inspector.GetRunAsync(foreign.Id, AbortToken)).Should().BeNull();
        (await inspector.GetRunAsync(differentCase.Id, AbortToken)).Should().BeNull();
        (await inspector.GetRunAsync(system.Id, AbortToken)).Should().BeNull();

        var page = await inspector.ListRunsAsync(new JobRunQuery(), cancellationToken: AbortToken);
        page.Runs.Select(run => run.Id).Should().Equal(own.Id);
        (await inspector.CountRunsAsync(new JobRunQuery(), cancellationToken: AbortToken)).Count.Should().Be(1);
        (
            await inspector.CountRunsAsync(
                new JobRunQuery { Tenant = JobTenantFilter.Of("t1") },
                cancellationToken: AbortToken
            )
        )
            .Count.Should()
            .Be(1);
    }

    [Theory]
    [InlineData("any")]
    [InlineData("system")]
    [InlineData("foreign")]
    public async Task should_refuse_a_filter_that_leaves_the_ambient_tenant(string filter)
    {
        await using var provider = _Services();
        var inspector = provider.GetRequiredService<IJobInspector>();
        var scheduler = provider.GetRequiredService<IJobScheduler>();
        var tenant = filter switch
        {
            "any" => JobTenantFilter.Any,
            "system" => JobTenantFilter.System,
            _ => JobTenantFilter.Of("t2"),
        };

        using var scope = _Tenant(provider, "t1");

        Func<Task>[] reads =
        [
            async () =>
                await inspector.ListRunsAsync(new JobRunQuery { Tenant = tenant }, cancellationToken: AbortToken),
            async () =>
                await inspector.CountRunsAsync(new JobRunQuery { Tenant = tenant }, cancellationToken: AbortToken),
            async () => await inspector.GetLiveJobIdsAsync([], tenant, AbortToken),
            async () => await inspector.GetLiveJobIdsAsync([Guid.NewGuid()], tenant, AbortToken),
            async () => await inspector.GetLiveCorrelationIdsAsync([], tenant, AbortToken),
            async () => await inspector.GetLiveCorrelationIdsAsync(["c"], tenant, AbortToken),
            async () => await scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery { Tenant = tenant }, AbortToken),
        ];

        foreach (var read in reads)
        {
            await read.Should().ThrowAsync<InvalidOperationException>();
        }
    }

    [Fact]
    public async Task should_page_both_kinds_with_a_cursor_bound_to_the_tenant_filter()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var timeJobs = new[] { _Job(), _Job(tenantId: "t1"), _Job(tenantId: "t2") };
        await store.AddTimeJobsAsync(timeJobs, AbortToken);
        var occurrence = await _AddOccurrenceAsync(store, JobStatus.Idle);
        var inspector = provider.GetRequiredService<IJobInspector>();

        var seen = new List<Guid>();
        JobRunCursor? cursor = null;

        do
        {
            var page = await inspector.ListRunsAsync(new JobRunQuery(), cursor, pageSize: 1, AbortToken);
            seen.AddRange(page.Runs.Select(run => run.Id));
            cursor = page.Next;
        } while (cursor is not null);

        seen.Should().BeEquivalentTo([.. timeJobs.Select(job => job.Id), occurrence.Id]);

        var system = new JobRunQuery { Tenant = JobTenantFilter.System };
        var systemPage = await inspector.ListRunsAsync(system, pageSize: 1, cancellationToken: AbortToken);
        systemPage.Next.Should().NotBeNull();
        (await inspector.CountRunsAsync(system, cancellationToken: AbortToken)).Count.Should().Be(2);

        var wrongTenant = async () =>
            await inspector.ListRunsAsync(
                new JobRunQuery { Tenant = JobTenantFilter.Of("t1") },
                systemPage.Next,
                pageSize: 1,
                AbortToken
            );
        var unfiltered = async () =>
            await inspector.ListRunsAsync(new JobRunQuery(), systemPage.Next, pageSize: 1, AbortToken);

        await wrongTenant.Should().ThrowAsync<ArgumentException>();
        await unfiltered.Should().ThrowAsync<ArgumentException>();

        // Naming every tenant is the same query as naming none, so its cursor carries over.
        var first = await inspector.ListRunsAsync(new JobRunQuery(), pageSize: 1, cancellationToken: AbortToken);
        var next = await inspector.ListRunsAsync(
            new JobRunQuery { Tenant = JobTenantFilter.Any },
            first.Next,
            pageSize: 1,
            AbortToken
        );
        next.Runs.Should().ContainSingle();
    }

    [Fact]
    public void should_refuse_a_tenant_filter_no_job_could_be_stored_under()
    {
        // Held here rather than as theory data: an unpaired surrogate does not survive a test case's serialization.
        string[] unusable = ["", "   ", " t1", "t1 ", "t\01", "t\n1", "t\ud8001", "t\udc001"];

        foreach (var tenantId in unusable)
        {
            var filter = () => JobTenantFilter.Of(tenantId);

            filter.Should().Throw<ArgumentException>().WithParameterName("tenantId");
        }
    }

    [Fact]
    public void should_bound_the_tenant_filter_by_the_stored_length()
    {
        var longest = new string('t', JobsTenancyOptions.TenantIdMaxLength);

        var overLength = () => JobTenantFilter.Of(longest + "t");

        JobTenantFilter.Of(longest).TenantId.Should().Be(longest);
        overLength.Should().Throw<ArgumentException>().WithParameterName("tenantId");
    }

    [Fact]
    public async Task should_report_only_live_job_and_correlation_ids()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var idle = _Job(JobStatus.Idle, correlationId: "idle");
        var queued = _Job(JobStatus.Queued, correlationId: "queued");
        var running = _Job(JobStatus.InProgress, correlationId: "running");
        var done = _Job(JobStatus.Succeeded, correlationId: "done");
        var failed = _Job(JobStatus.Failed, correlationId: "failed");
        var foreign = _Job(JobStatus.Idle, tenantId: "t2", correlationId: "foreign");
        await store.AddTimeJobsAsync([idle, queued, running, done, failed, foreign], AbortToken);
        var liveOccurrence = await _AddOccurrenceAsync(store, JobStatus.Idle, correlationId: "cron-live");
        var doneOccurrence = await _AddOccurrenceAsync(store, JobStatus.Succeeded, correlationId: "cron-done");
        var inspector = provider.GetRequiredService<IJobInspector>();
        Guid[] ids =
        [
            idle.Id,
            queued.Id,
            running.Id,
            done.Id,
            failed.Id,
            foreign.Id,
            liveOccurrence.Id,
            doneOccurrence.Id,
            Guid.NewGuid(),
        ];
        string[] correlations =
        [
            "idle",
            "IDLE",
            "queued",
            "running",
            "done",
            "failed",
            "foreign",
            "cron-live",
            "cron-done",
        ];

        (await inspector.GetLiveJobIdsAsync(ids, AbortToken))
            .Should()
            .BeEquivalentTo([idle.Id, queued.Id, running.Id, foreign.Id, liveOccurrence.Id]);
        (await inspector.GetLiveCorrelationIdsAsync(correlations, AbortToken))
            .Should()
            .BeEquivalentTo(["idle", "queued", "running", "foreign", "cron-live"]);
        (await inspector.GetLiveJobIdsAsync([], AbortToken)).Should().BeEmpty();
        (await inspector.GetLiveCorrelationIdsAsync([], AbortToken)).Should().BeEmpty();
        (await inspector.GetLiveJobIdsAsync(ids, JobTenantFilter.System, AbortToken))
            .Should()
            .BeEquivalentTo([idle.Id, queued.Id, running.Id, liveOccurrence.Id]);

        using var scope = _Tenant(provider, "t2");

        (await inspector.GetLiveJobIdsAsync(ids, AbortToken)).Should().Equal(foreign.Id);
        (await inspector.GetLiveCorrelationIdsAsync(correlations, AbortToken)).Should().Equal("foreign");
    }

    [Fact]
    public async Task should_find_the_current_generation_by_business_key_until_it_is_replaced()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var key = new JobKey("order-1");
        var scope = new JobKeyScope("deadline", "t1");
        var candidate = _Keyed("t1");
        var scheduled = await store.ScheduleKeyedTimeJobAsync(key, candidate, cancellationToken: AbortToken);
        var inspector = provider.GetRequiredService<IJobInspector>();

        var pending = (await inspector.FindByBusinessKeyAsync(scope, key, AbortToken))!;

        pending.RunId.Should().Be(scheduled.RunId!.Value);
        pending.Generation.Should().Be(scheduled.Generation!.Value);
        pending.BusinessKey.Should().Be("order-1");
        pending.Function.Should().Be("deadline");
        pending.TenantId.Should().Be("t1");
        pending.Status.Should().Be(JobStatus.Idle);

        var replacement = _Keyed("t1");
        replacement.Request = [9];
        var replaced = await store.ScheduleKeyedTimeJobAsync(key, replacement, pending.Generation, AbortToken);
        var current = (await inspector.FindByBusinessKeyAsync(scope, key, AbortToken))!;
        current.RunId.Should().Be(replaced.RunId!.Value);
        current.Generation.Should().BeGreaterThan(pending.Generation);

        await store.CancelKeyedTimeJobAsync(scope, key, current.Generation, AbortToken);
        var cancelled = (await inspector.FindByBusinessKeyAsync(scope, key, AbortToken))!;
        cancelled.RunId.Should().Be(current.RunId);
        cancelled.Status.Should().Be(JobStatus.Cancelled);

        (await inspector.FindByBusinessKeyAsync(scope, new JobKey("ORDER-1"), AbortToken)).Should().BeNull();
        (await inspector.FindByBusinessKeyAsync(new JobKeyScope("deadline"), key, AbortToken)).Should().BeNull();
    }

    [Theory]
    [InlineData("t2")]
    [InlineData(null)]
    public async Task should_refuse_a_business_key_scope_outside_the_ambient_tenant(string? scopeTenant)
    {
        await using var provider = _Services();
        var inspector = provider.GetRequiredService<IJobInspector>();

        using var scope = _Tenant(provider, "t1");

        var find = async () =>
            await inspector.FindByBusinessKeyAsync(
                new JobKeyScope("deadline", scopeTenant),
                new JobKey("order-1"),
                AbortToken
            );

        await find.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_refuse_the_enlisted_inspector_on_a_completed_or_disposed_unit()
    {
        await using var provider = _Services();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var completed = await factory.BeginAsync(cancellationToken: AbortToken);
        var disposed = await factory.BeginAsync(cancellationToken: AbortToken);
        var heldPastCompletion = completed.JobInspector;
        var heldPastDisposal = disposed.JobInspector;
        completed.JobInspector.Should().BeSameAs(heldPastCompletion);
        heldPastCompletion.Should().NotBeSameAs(provider.GetRequiredService<IJobInspector>());

        await completed.CompleteAsync(AbortToken);
        await disposed.DisposeAsync();

        var accessor = () => completed.JobInspector;
        var afterCompletion = async () => await heldPastCompletion.GetRunAsync(Guid.NewGuid(), AbortToken);
        var afterDisposal = async () => await heldPastDisposal.GetRunAsync(Guid.NewGuid(), AbortToken);

        accessor.Should().Throw<InvalidOperationException>();
        await afterCompletion.Should().ThrowAsync<InvalidOperationException>();
        await afterDisposal.Should().ThrowAsync<ObjectDisposedException>();
        await completed.DisposeAsync();
    }

    [Fact]
    public async Task should_refuse_an_enlisted_read_on_a_unit_without_a_relational_resource()
    {
        await using var provider = _Services();

        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unit, cancellationToken) =>
                {
                    var read = async () => await unit.JobInspector.GetRunAsync(Guid.NewGuid(), cancellationToken);

                    await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*relational*");
                },
                AbortToken
            );
    }

    [Fact]
    public async Task should_refuse_an_enlisted_read_when_the_store_cannot_join_a_unit()
    {
        await using var provider = _Services();
        await using var unit = provider.GetRequiredService<IUnitOfWorkFactory>().Enlist(_RelationalResource());

        var read = async () => await unit.JobInspector.ListRunsAsync(new JobRunQuery(), cancellationToken: AbortToken);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot read inside a unit of work*");
    }

    [Fact]
    public async Task should_read_through_the_unit_transaction_with_the_scoped_tenant()
    {
        var persistence = Substitute.For<IJobPersistenceProvider, ICoordinatedJobWriter>();
        var writer = (ICoordinatedJobWriter)persistence;
        var queries = new List<JobRunQuery>();
        writer
            .ReadRunRowsAsync(default, default!, default, default, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                queries.Add(call.Arg<JobRunQuery>());

                return Task.FromResult<IReadOnlyList<JobRunSummary>>([]);
            });
        await using var provider = _Services();
        var resource = _RelationalResource();
        await using var unit = provider.GetRequiredService<IUnitOfWorkFactory>().Enlist(resource);
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        var inspector = new UnitOfWorkJobInspector(unit, persistence, currentTenant);

        using var scope = currentTenant.Change("t1");
        var page = await inspector.ListRunsAsync(new JobRunQuery(), cancellationToken: AbortToken);

        page.Runs.Should().BeEmpty();
        queries.Should().HaveCount(2).And.OnlyContain(query => query.Tenant == JobTenantFilter.Of("t1"));
        writer.Received().ValidateContext(resource);
        await persistence.DidNotReceiveWithAnyArgs().ListJobRunsAsync(default!, default, default, AbortToken);
    }

    [Fact]
    public async Task should_erase_only_finished_and_unleased_job_payloads()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        JobStatus[] terminal =
        [
            JobStatus.Succeeded,
            JobStatus.DueDone,
            JobStatus.Failed,
            JobStatus.Cancelled,
            JobStatus.Skipped,
        ];
        var finished = terminal.Select(status => _Job(status)).ToArray();
        var live = new[] { _Job(JobStatus.Idle), _Job(JobStatus.Queued), _Job(JobStatus.InProgress) };
        var leased = _Job(JobStatus.Failed);
        leased.Lease = new RowLeaseSnapshot(
            Generation: 1,
            RowLeaseState.Active,
            _Now.AddMinutes(1),
            Holder: "node-a",
            TakeoverCount: 0
        );
        await store.AddTimeJobsAsync([.. finished, .. live, leased], AbortToken);
        var occurrence = await _AddOccurrenceAsync(store, JobStatus.Succeeded);
        var scheduler = provider.GetRequiredService<IJobScheduler>();

        var result = await scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken);

        result.Should().Be(new JobPayloadErasureResult { TimeJobRequestsErased = finished.Length });

        foreach (var job in finished)
        {
            (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Request.Should().BeNull();
        }

        foreach (var job in live.Append(leased))
        {
            (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Request.Should().NotBeNull();
        }

        var keptOccurrence = (await store.GetCronJobOccurrenceByIdAsync(occurrence.Id, AbortToken))!;
        keptOccurrence.CronJob.Request.Should().NotBeNull();
        keptOccurrence.Request.Should().NotBeNull();
        (await scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken)).TotalAffected.Should().Be(0);
    }

    [Fact]
    public async Task should_erase_only_what_the_cutoff_correlation_and_job_ids_select()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var old = _Job(JobStatus.Succeeded, correlationId: "a");
        old.ExecutedAt = _Now.AddDays(-10);
        var atCutoff = _Job(JobStatus.Succeeded, correlationId: "a");
        atCutoff.ExecutedAt = _Now.AddDays(-5);
        var otherCorrelation = _Job(JobStatus.Succeeded, correlationId: "A");
        otherCorrelation.ExecutedAt = _Now.AddDays(-10);
        var notListed = _Job(JobStatus.Succeeded, correlationId: "a");
        notListed.ExecutedAt = _Now.AddDays(-10);
        await store.AddTimeJobsAsync([old, atCutoff, otherCorrelation, notListed], AbortToken);
        var scheduler = provider.GetRequiredService<IJobScheduler>();

        var result = await scheduler.ErasePayloadsAsync(
            new JobPayloadErasureQuery
            {
                CompletedBefore = _Now.AddDays(-5),
                CorrelationId = "a",
                JobIds = [old.Id, atCutoff.Id, otherCorrelation.Id],
            },
            AbortToken
        );

        result.TimeJobRequestsErased.Should().Be(1);
        (await store.GetTimeJobByIdAsync(old.Id, AbortToken))!.Request.Should().BeNull();

        foreach (var job in new[] { atCutoff, otherCorrelation, notListed })
        {
            (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Request.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task should_erase_in_bounded_batches_until_nothing_remains()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var jobs = Enumerable.Range(0, 5).Select(_ => _Job(JobStatus.Succeeded)).ToArray();
        await store.AddTimeJobsAsync(jobs, AbortToken);
        var scheduler = provider.GetRequiredService<IJobScheduler>();
        var query = new JobPayloadErasureQuery { BatchSize = 2 };

        var results = new List<JobPayloadErasureResult>();

        do
        {
            results.Add(await scheduler.ErasePayloadsAsync(query, AbortToken));
        } while (results[^1].HasMore && results.Count < jobs.Length);

        results.Select(result => result.TimeJobRequestsErased).Should().Equal(2, 2, 1);
        results.Select(result => result.HasMore).Should().Equal(true, true, false);
    }

    [Fact]
    public async Task should_erase_only_the_ambient_tenant_payloads()
    {
        await using var provider = _Services();
        var store = _Store(provider);
        var own = _Job(JobStatus.Succeeded, tenantId: "t1");
        var foreign = _Job(JobStatus.Succeeded, tenantId: "t2");
        var system = _Job(JobStatus.Succeeded);
        await store.AddTimeJobsAsync([own, foreign, system], AbortToken);
        var scheduler = provider.GetRequiredService<IJobScheduler>();

        using (_Tenant(provider, "t1"))
        {
            (await scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery(), AbortToken))
                .TimeJobRequestsErased.Should()
                .Be(1);
        }

        (await store.GetTimeJobByIdAsync(own.Id, AbortToken))!.Request.Should().BeNull();
        (await store.GetTimeJobByIdAsync(foreign.Id, AbortToken))!.Request.Should().NotBeNull();
        (await store.GetTimeJobByIdAsync(system.Id, AbortToken))!.Request.Should().NotBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(JobPayloadErasureQuery.MaxBatchSize + 1)]
    public async Task should_refuse_an_erasure_batch_out_of_range(int batchSize)
    {
        await using var provider = _Services();
        var scheduler = provider.GetRequiredService<IJobScheduler>();

        var erase = async () =>
            await scheduler.ErasePayloadsAsync(new JobPayloadErasureQuery { BatchSize = batchSize }, AbortToken);

        await erase.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private static ServiceProvider _Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static IJobPersistenceProvider _Store(IServiceProvider provider) =>
        provider.GetRequiredService<IJobPersistenceProvider>();

    private static IDisposable _Tenant(IServiceProvider provider, string tenantId) =>
        provider.GetRequiredService<ICurrentTenant>().Change(tenantId);

    private static TimeJobEntity _Job(
        JobStatus status = JobStatus.Idle,
        string? tenantId = null,
        string? correlationId = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = status,
            TenantId = tenantId,
            CorrelationId = correlationId,
            Request = [1, 2, 3],
            ScheduledAt = _Now.AddMinutes(10),
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };

    private static TimeJobEntity _Keyed(string tenantId) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "deadline",
            ContractVersion = "1",
            TenantId = tenantId,
            ScheduledAt = _Now.AddDays(1),
            Request = [1, 2, 3],
        };

    private async Task<CronJobOccurrenceEntity> _AddOccurrenceAsync(
        IJobPersistenceProvider store,
        JobStatus status,
        string? correlationId = null
    )
    {
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron-fn",
            Expression = "* * * * *",
            Request = [4, 5, 6],
            CorrelationId = correlationId,
        };
        await store.InsertCronJobsAsync([definition], AbortToken);
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = definition.Id,
            Status = status,
            ScheduledAt = _Now.AddMinutes(1),
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };
        await store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        return occurrence;
    }

    private static FakeRelationalResource _RelationalResource()
    {
        var connection = Substitute.For<DbConnection>();
        connection.State.Returns(ConnectionState.Open);

        return new(new LiveTransaction(connection));
    }

    private sealed class LiveTransaction(DbConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.Unspecified;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();
    }

    private sealed class FakeRelationalResource(DbTransaction transaction) : IRelationalUnitOfWorkResource
    {
        public DbConnection Connection => Transaction.Connection!;

        public DbTransaction Transaction { get; } = transaction;

        public bool IsOwned => false;

        public bool IsTransactionCompleted => false;

        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
