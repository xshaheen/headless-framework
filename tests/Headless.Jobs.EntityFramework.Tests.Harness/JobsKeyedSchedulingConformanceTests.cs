// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Reliability;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public abstract partial class JobsKeyedSchedulingConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task keyed_provider_operation_matrix_survives_restart()
    {
        await using (
            var host = await fixture.StartHostAsync("keyed-matrix", start: false, cancellationToken: AbortToken)
        )
        {
            var store = host.Persistence;
            await JobsKeyedSchedulingScenarios.RunAsync(store, AbortToken);
            var contextFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
            await using var parentMapping = await contextFactory.CreateDbContextAsync(AbortToken);
            await JobsKeyedSchedulingScenarios.RunParentAttachmentRejectionsAsync(
                store,
                host.TimeJobs,
                (job, parentId) => parentMapping.Entry(job).Property(row => row.ParentId).CurrentValue = parentId,
                AbortToken
            );
            var claim = new EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>(
                contextFactory,
                host.Services.GetRequiredService<TimeProvider>(),
                host.Services.GetRequiredService<IGuidGenerator>(),
                new HarnessFixedOwnerIdentity("keyed-tests@1"),
                host.Services.GetRequiredService<SchedulerOptionsBuilder>()
            );
            await JobsKeyedSchedulingScenarios.RunClaimRacesAsync(
                store,
                async candidate =>
                    (await claim.ClaimTimeJobsAsync([candidate], AbortToken).ToArrayAsync(AbortToken)).Length == 1,
                AbortToken
            );
            await JobsKeyedSchedulingScenarios.RunLegacyMutationRacesAsync(store, AbortToken);

            var unknownKey = new JobKey("unknown-algorithm");
            var unknown = await store.ScheduleKeyedTimeJobAsync(
                unknownKey,
                JobsKeyedSchedulingScenarios.Candidate(),
                cancellationToken: AbortToken
            );
            await using var context = await contextFactory.CreateDbContextAsync(AbortToken);
            await context
                .Set<TimeJobEntity>()
                .Where(row => row.Id == unknown.RunId)
                .ExecuteUpdateAsync(setter => setter.SetProperty(row => row.FingerprintAlgorithm, "v99"), AbortToken);
            var observe = () =>
                store.ScheduleKeyedTimeJobAsync(
                    unknownKey,
                    JobsKeyedSchedulingScenarios.Candidate(),
                    cancellationToken: AbortToken
                );
            await observe.Should().ThrowAsync<NotSupportedException>();
            (await store.ScheduleKeyedTimeJobAsync(unknownKey, JobsKeyedSchedulingScenarios.Candidate(), 1, AbortToken))
                .Disposition.Should()
                .Be(JobScheduleDisposition.Replaced);
        }

        await using var restarted = await fixture.StartPeerHostAsync(
            "keyed-restarted",
            start: false,
            cancellationToken: AbortToken
        );
        var result = await restarted.Persistence.ScheduleKeyedTimeJobAsync(
            new JobKey("invoice-42"),
            JobsKeyedSchedulingScenarios.Candidate(),
            cancellationToken: AbortToken
        );
        result.Disposition.Should().Be(JobScheduleDisposition.Existing);
        result.Generation.Should().Be(2);
        result.State.Should().Be(Headless.Jobs.JobStatus.Cancelled);
    }

    [Fact]
    public virtual async Task cancel_keyed_time_job_stamps_cancel_requested_at_and_schedule_conflict_keeps_empty_id()
    {
        await using var host = await fixture.StartHostAsync(
            "keyed-cancel-and-conflict",
            start: false,
            cancellationToken: AbortToken
        );
        var store = host.Persistence;
        var key = new JobKey("cancel-stamp-key");
        var initial = JobsKeyedSchedulingScenarios.Candidate();
        var created = await store.ScheduleKeyedTimeJobAsync(key, initial, cancellationToken: AbortToken);
        created.Disposition.Should().Be(JobScheduleDisposition.Created);

        var scope = new JobKeyScope(initial.Function, tenantId: null);
        var cancelled = await store.CancelKeyedTimeJobAsync(scope, key, expectedGeneration: 1, AbortToken);
        cancelled.Disposition.Should().Be(JobScheduleDisposition.Cancelled);

        var storedCancelled = (await store.GetTimeJobByIdAsync(created.RunId!.Value, AbortToken))!;
        storedCancelled.CancelRequested.Should().BeTrue();
        storedCancelled.CancelRequestedAt.Should().NotBeNull("CancelKeyedTimeJobAsync must stamp CancelRequestedAt");

        // Replacing a non-replaceable (Cancelled) generation with Id == Guid.Empty must return Conflict without
        // mutating the caller's job.Id to an unpersisted phantom Guid.
        var replacement = JobsKeyedSchedulingScenarios.Candidate();
        replacement.Id = Guid.Empty;
        var conflict = await store.ScheduleKeyedTimeJobAsync(
            key,
            replacement,
            expectedGeneration: 1,
            cancellationToken: AbortToken
        );

        conflict.Disposition.Should().Be(JobScheduleDisposition.Conflict);
        conflict.RunId.Should().Be(created.RunId);
        replacement
            .Id.Should()
            .Be(Guid.Empty, "a Conflict result must not stamp a phantom unpersisted Guid onto job.Id");
    }

    [Fact]
    public virtual async Task keyed_constraints_follow_custom_column_mappings()
    {
        await fixture.ResetDatabaseAsync(AbortToken);
        await using var host = new StartedJobsHost(
            fixture.BuildMappedHost<RenamedKeyedJobsDbContext>("keyed-mapped", HeadlessStorageDefaults.Schema),
            started: false
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<RenamedKeyedJobsDbContext>(host.Host, AbortToken);
        await using var context = await host
            .Services.GetRequiredService<IDbContextFactory<RenamedKeyedJobsDbContext>>()
            .CreateDbContextAsync(AbortToken);

        await JobsKeyedSchedulingScenarios.RunAsync(host.Persistence, AbortToken);
        var retained = await context
            .Set<TimeJobEntity>()
            .AsNoTracking()
            .FirstAsync(row => row.BusinessKey != null, AbortToken);
        var clearFingerprint = () =>
            context
                .Set<TimeJobEntity>()
                .Where(row => row.Id == retained.Id)
                .ExecuteUpdateAsync(
                    setter => setter.SetProperty(row => row.IntentFingerprint, (string?)null),
                    AbortToken
                );
        await clearFingerprint.Should().ThrowAsync<DbException>();
    }

    [Fact]
    public virtual async Task fresh_schema_enforces_keyed_metadata_and_scoped_uniqueness()
    {
        await using var host = await fixture.StartHostAsync(
            "keyed-schema",
            start: false,
            cancellationToken: AbortToken
        );
        await _AssertKeyedSchemaConstraintsAsync(
            host.Persistence,
            host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
        );
    }

    [Fact]
    public virtual Task manual_job_configuration_requires_explicit_ordinal_scope() =>
        _AssertManualConfigurationRejectedAsync<DirectJobsDbContext>("manual", "*collation*");

    [Fact]
    public virtual async Task coordinated_manual_nonordinal_model_rejects_keyed_operations_before_middleware()
    {
        var probe = new JobsScheduleMiddlewareProbe();
        await using var host = await _CreateManualHostAsync<DirectJobsDbContext>(probe);
        await fixture.CreateProbeTableAsync(AbortToken);
        var ordinary = JobsKeyedSchedulingScenarios.Candidate();
        ordinary.Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName;
        await host.TimeJobs.AddAsync(ordinary, AbortToken);
        probe.Calls.Should().Be(1);

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, ct) =>
            {
                // The enlisted receiver over the unit RunCoordinatedTransactionAsync began: the write joins that
                // transaction, so the preflight runs against the store the unit is bound to.
                var scopedManager = unitOfWork.TimeJobs<TimeJobEntity>();
                var keyed = JobsKeyedSchedulingScenarios.Candidate();
                keyed.Function = ordinary.Function;
                var key = new JobKey("nonordinal-preflight");
                var schedule = () => scopedManager.ScheduleKeyedAsync(key, keyed, cancellationToken: ct);
                await schedule.Should().ThrowAsync<InvalidOperationException>().WithMessage("*collation*");
                probe
                    .Calls.Should()
                    .Be(
                        1,
                        "the ordinary call proves middleware is live, but invalid keyed models must reject before it"
                    );
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);

                var cancel = () =>
                    scopedManager.CancelKeyedAsync(new JobKeyScope(ordinary.Function), key, 1, cancellationToken: ct);
                await cancel.Should().ThrowAsync<InvalidOperationException>().WithMessage("*collation*");
                probe.Calls.Should().Be(1);
                connection.State.Should().Be(System.Data.ConnectionState.Open);
                transaction.Connection.Should().BeSameAs(connection);
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, ct);
            },
            AbortToken
        );

        await using var context = await host
            .Services.GetRequiredService<IDbContextFactory<DirectJobsDbContext>>()
            .CreateDbContextAsync(AbortToken);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(2);
        (await context.Set<TimeJobEntity>().CountAsync(AbortToken)).Should().Be(1);
        (await context.Set<TimeJobEntity>().AnyAsync(row => row.BusinessKey != null, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task manual_keyed_constraints_follow_custom_column_mappings()
    {
        await using var host = await _CreateManualHostAsync<OrdinalJobsDbContext>();
        await JobsKeyedSchedulingScenarios.RunAsync(host.Persistence, AbortToken);
        await _AssertKeyedSchemaConstraintsAsync(
            host.Persistence,
            host.Services.GetRequiredService<IDbContextFactory<OrdinalJobsDbContext>>()
        );
    }

    [Fact]
    public virtual Task manual_keyed_configuration_requires_finalization() =>
        _AssertManualConfigurationRejectedAsync<UnfinalizedJobsDbContext>("unfinalized", "*FinalizeJobsModel*");

    [Fact]
    public virtual async Task coordinated_add_rejects_retained_keyed_parent_before_batch_effects()
    {
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "keyed-parent-guard",
            cancellationToken: AbortToken
        );
        var store = host.Persistence;
        var key = new JobKey("coordinated-parent");
        var first = await store.ScheduleKeyedTimeJobAsync(
            key,
            JobsKeyedSchedulingScenarios.Candidate(),
            cancellationToken: AbortToken
        );
        var second = await store.ScheduleKeyedTimeJobAsync(
            key,
            JobsKeyedSchedulingScenarios.Candidate([4]),
            1,
            AbortToken
        );
        await using var parentMapping = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(AbortToken);
        Guid[] parentIds = [first.RunId!.Value, second.RunId!.Value];
        foreach (var parentId in parentIds)
        {
            var child = JobsKeyedSchedulingScenarios.Candidate();
            parentMapping.Entry(child).Property(row => row.ParentId).CurrentValue = parentId;
            var unrelated = JobsKeyedSchedulingScenarios.Candidate();
            await fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, _, connection, transaction, ct) =>
                {
                    var relational = new FixedRelationalResource(connection, transaction);
                    var write = () =>
                        ((ICoordinatedJobWriter<TimeJobEntity, CronJobEntity>)store).WriteTimeJobsAsync(
                            [unrelated, child],
                            seeder: null,
                            relational,
                            ct
                        );
                    await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("*keyed*parent*");
                },
                AbortToken
            );
            (await store.GetTimeJobByIdAsync(child.Id, AbortToken)).Should().BeNull();
            (await store.GetTimeJobByIdAsync(unrelated.Id, AbortToken)).Should().BeNull();
        }
    }

    private async Task _AssertManualConfigurationRejectedAsync<TContext>(string keyValue, string expectedMessage)
        where TContext : DbContext
    {
        await using var host = await _CreateManualHostAsync<TContext>();
        var store = host.Persistence;
        await store.AddTimeJobsAsync([JobsKeyedSchedulingScenarios.Candidate()], AbortToken);
        var schedule = () =>
            store.ScheduleKeyedTimeJobAsync(
                new JobKey(keyValue),
                JobsKeyedSchedulingScenarios.Candidate(),
                cancellationToken: AbortToken
            );
        await schedule.Should().ThrowAsync<InvalidOperationException>().WithMessage(expectedMessage);
        var cancel = () =>
            store.CancelKeyedTimeJobAsync(new JobKeyScope("deadline"), new JobKey(keyValue), 1, AbortToken);
        await cancel.Should().ThrowAsync<InvalidOperationException>().WithMessage(expectedMessage);
        await using var context = await host
            .Services.GetRequiredService<IDbContextFactory<TContext>>()
            .CreateDbContextAsync(AbortToken);
        (await context.Set<TimeJobEntity>().CountAsync(AbortToken)).Should().Be(1);
    }

    private static async Task _AssertKeyedSchemaConstraintsAsync<TContext>(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        IDbContextFactory<TContext> factory
    )
        where TContext : DbContext
    {
        var parent = JobsKeyedSchedulingScenarios.Candidate();
        await store.AddTimeJobsAsync([parent], AbortToken);

        string?[] tenants = [null, "tenant-a"];
        string[] requiredProperties =
        [
            nameof(TimeJobEntity.BusinessKey),
            nameof(TimeJobEntity.IntentFingerprint),
            nameof(TimeJobEntity.FingerprintAlgorithm),
            nameof(TimeJobEntity.Generation),
            nameof(TimeJobEntity.IsCurrentGeneration),
        ];

        foreach (var tenant in tenants)
        {
            var candidate = JobsKeyedSchedulingScenarios.Candidate();
            candidate.TenantId = tenant;
            var key = new JobKey("schema-deadline");
            var first = await store.ScheduleKeyedTimeJobAsync(key, candidate, cancellationToken: AbortToken);
            var replacement = JobsKeyedSchedulingScenarios.Candidate([4]);
            replacement.TenantId = tenant;
            var current = await store.ScheduleKeyedTimeJobAsync(key, replacement, 1, AbortToken);
            first.Disposition.Should().Be(JobScheduleDisposition.Created);
            current.Disposition.Should().Be(JobScheduleDisposition.Replaced);
            var currentId = current.RunId!.Value;

            // Direct EF writes bypass the Jobs API, proving the actual database constraints independently.
            foreach (var property in requiredProperties)
            {
                await assertRejectedUpdate(currentId, property, null);
            }

            await assertRejectedUpdate(currentId, nameof(TimeJobEntity.Generation), 0L);
            await assertRejectedUpdate(currentId, nameof(TimeJobEntity.Generation), -1L);
            await assertRejectedUpdate(currentId, nameof(TimeJobEntity.ParentId), parent.Id);
            await assertRejectedUpdate(
                currentId,
                nameof(TimeJobEntity.RunCondition),
                Headless.Jobs.RunCondition.OnSuccess
            );

            // A different generation isolates the current-key index from the generation-history index.
            await assertRejectedDuplicate(currentId, 3L);
            await assertRejectedDuplicate(first.RunId!.Value, 1L);
            await using var observed = await factory.CreateDbContextAsync(AbortToken);
            var rows = await observed
                .Set<TimeJobEntity>()
                .Where(row => row.BusinessKey == key.Value && row.TenantId == tenant)
                .OrderBy(row => row.Generation)
                .ToListAsync(AbortToken);
            rows.Select(row => row.Generation).Should().Equal(1L, 2L);
            rows.Count(row => row.IsCurrentGeneration == true).Should().Be(1);
        }

        async Task assertRejectedWrite(Func<TContext, Task> prepare)
        {
            await using var context = await factory.CreateDbContextAsync(AbortToken);
            await prepare(context);
            var write = () => context.SaveChangesAsync(AbortToken);
            var failure = await write.Should().ThrowAsync<DbUpdateException>();
            failure.Which.InnerException.Should().BeAssignableTo<DbException>();
        }

        Task assertRejectedUpdate(Guid id, string property, object? value) =>
            assertRejectedWrite(async context =>
            {
                var row = await context.Set<TimeJobEntity>().SingleAsync(row => row.Id == id, AbortToken);
                context.Entry(row).Property(property).CurrentValue = value;
            });

        Task assertRejectedDuplicate(Guid id, long generation) =>
            assertRejectedWrite(async context =>
            {
                var row = await context
                    .Set<TimeJobEntity>()
                    .AsNoTracking()
                    .SingleAsync(row => row.Id == id, AbortToken);
                row.Id = Guid.NewGuid();
                context.Add(row);
                context.Entry(row).Property(nameof(TimeJobEntity.Generation)).CurrentValue = generation;
            });
    }

    private async Task<StartedJobsHost> _CreateManualHostAsync<TContext>(
        JobsScheduleMiddlewareProbe? scheduleProbe = null
    )
        where TContext : DbContext
    {
        await fixture.ResetDatabaseAsync(AbortToken);
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddHeadlessCoordination(fixture.ConfigureCoordination);
        builder.Services.AddDbContext<TContext>(fixture.ConfigureStore);
        builder.Services.AddHeadlessJobs(options =>
        {
            options.DisableBackgroundServices();
            options.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<CoordinatedJobsModule>();
            options.UseEntityFramework(ef =>
                ef.UsePortableClaims(fixture.Dialect)
                    .UseApplicationDbContext<TContext>(ConfigurationType.IgnoreModelCustomizer)
            );
        });
        if (scheduleProbe is not null)
        {
            builder.Services.AddSingleton(scheduleProbe);
            fixture.ConfigureUnitOfWork(builder.Services);
        }

        builder.Services.AddDeployStepsOnStartup();
        var host = new StartedJobsHost(builder.Build(), started: false);
        try
        {
            await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<TContext>(host.Host, AbortToken);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static string _OrdinalCollation(string? providerName) =>
        string.Equals(providerName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
            ? "Latin1_General_100_BIN2"
            : "C";

    private static void _ApplyJobsConfigurations(
        ModelBuilder modelBuilder,
        string? providerName,
        string? collation = null
    )
    {
        var naming = HeadlessStorageNaming.ForProvider(providerName);
        modelBuilder.ApplyConfiguration(
            new TimeJobConfigurations<TimeJobEntity>(HeadlessStorageDefaults.Schema, naming, collation)
        );
        modelBuilder.ApplyConfiguration(
            new CronJobConfigurations<CronJobEntity>(HeadlessStorageDefaults.Schema, naming, collation)
        );
        modelBuilder.ApplyConfiguration(
            new CronJobOccurrenceConfigurations<CronJobEntity>(HeadlessStorageDefaults.Schema, naming, collation)
        );
    }

    private static void _RenameKeyedColumns(ModelBuilder modelBuilder)
    {
        var row = modelBuilder.Entity<TimeJobEntity>();
        row.Property(job => job.BusinessKey).HasColumnName("business_key");
        row.Property(job => job.IntentFingerprint).HasColumnName("intent_hash");
        row.Property(job => job.FingerprintAlgorithm).HasColumnName("hash_algorithm");
        row.Property(job => job.Generation).HasColumnName("key_generation");
        row.Property(job => job.IsCurrentGeneration).HasColumnName("is_current");
        row.Property(job => job.TenantId).HasColumnName("tenant_key");
        row.Property(job => job.Function).HasColumnName("function_key");
        row.Property(job => job.ParentId).HasColumnName("parent_key");
        row.Property(job => job.RunCondition).HasColumnName("run_condition");
    }

    private sealed class OrdinalJobsDbContext(DbContextOptions<OrdinalJobsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ApplyJobsConfigurations(modelBuilder, Database.ProviderName, _OrdinalCollation(Database.ProviderName));
            modelBuilder.Entity<TimeJobEntity>().ToTable("consumer_time_jobs", "consumer_jobs");
            _RenameKeyedColumns(modelBuilder);
            modelBuilder.FinalizeJobsModel<TimeJobEntity>(this);
        }
    }

    private sealed class UnfinalizedJobsDbContext(DbContextOptions<UnfinalizedJobsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseCollation(_OrdinalCollation(Database.ProviderName));
            _ApplyJobsConfigurations(modelBuilder, Database.ProviderName);
        }
    }

    private sealed class DirectJobsDbContext(DbContextOptions<DirectJobsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ApplyJobsConfigurations(modelBuilder, Database.ProviderName);
            modelBuilder.FinalizeJobsModel<TimeJobEntity>(this);
        }
    }

    private sealed class RenamedKeyedJobsDbContext(DbContextOptions<RenamedKeyedJobsDbContext> options)
        : JobsDbContext<TimeJobEntity, CronJobEntity>(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            _RenameKeyedColumns(modelBuilder);
        }
    }
}
