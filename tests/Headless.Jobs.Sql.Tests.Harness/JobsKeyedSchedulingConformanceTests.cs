// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Reliability;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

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
            var contextFactory = host.Services.GetRequiredService<JobsTestDbFactory>();
            await JobsKeyedSchedulingScenarios.RunParentAttachmentRejectionsAsync(
                store,
                host.TimeJobs,
                (job, parentId) => job.ParentId = parentId,
                AbortToken
            );
            await JobsKeyedSchedulingScenarios.RunClaimRacesAsync(
                store,
                async candidate =>
                    (await store.QueueTimeJobsAsync([candidate], AbortToken).ToArrayAsync(AbortToken)).Length == 1,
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
    public virtual async Task fresh_schema_enforces_keyed_metadata_and_scoped_uniqueness()
    {
        await using var host = await fixture.StartHostAsync(
            "keyed-schema",
            start: false,
            cancellationToken: AbortToken
        );
        await _AssertKeyedSchemaConstraintsAsync(host);
    }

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
        Guid[] parentIds = [first.RunId!.Value, second.RunId!.Value];
        foreach (var parentId in parentIds)
        {
            var child = JobsKeyedSchedulingScenarios.Candidate();
            child.ParentId = parentId;
            var unrelated = JobsKeyedSchedulingScenarios.Candidate();
            await fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, _, connection, transaction, ct) =>
                {
                    var relational = new FixedRelationalResource(connection, transaction);
                    var write = () =>
                        ((ICoordinatedJobWriter)store).WriteTimeJobsAsync(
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

    private async Task _AssertKeyedSchemaConstraintsAsync(StartedJobsHost host)
    {
        var store = host.Persistence;
        var factory = host.Services.GetRequiredService<JobsTestDbFactory>();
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
        var table = new JobsRelationalTables(fixture.Dialect, HeadlessStorageDefaults.Schema).TimeJobs;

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

            // Direct SQL writes bypass the Jobs API, proving the actual database constraints independently.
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
                nameof(Headless.Jobs.RunCondition.OnSuccess)
            );

            // A different generation isolates the current-key index from the generation-history index.
            await assertRejectedDuplicate(currentId, 3L);
            await assertRejectedDuplicate(first.RunId!.Value, 1L);
            await using var observed = await factory.CreateDbContextAsync(AbortToken);
            var rows = await observed
                .Set<TimeJobEntity>()
                .Where(row =>
                    string.Equals(row.BusinessKey, key.Value, StringComparison.Ordinal)
                    && string.Equals(row.TenantId, tenant, StringComparison.Ordinal)
                )
                .OrderBy(row => row.Generation)
                .ToListAsync(AbortToken);
            rows.Select(row => row.Generation).Should().Equal(1L, 2L);
            rows.Count(row => row.IsCurrentGeneration == true).Should().Be(1);
        }

        async Task assertRejectedUpdate(Guid id, string property, object? value)
        {
            var write = () =>
                fixture.ExecuteSqlAsync(
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"{property}\" = @value WHERE \"Id\" = @id;",
                    AbortToken,
                    ("@value", value),
                    ("@id", id)
                );
            await write.Should().ThrowAsync<DbException>($"the database must reject {property} = {value ?? "NULL"}");
        }

        // Copies one stored row under a new id and the given generation.
        async Task assertRejectedDuplicate(Guid sourceId, long generation)
        {
            var id = fixture.Dialect.Quote(fixture.Dialect.Name("Id"));
            var generationColumn = fixture.Dialect.Quote(fixture.Dialect.Name(nameof(TimeJobEntity.Generation)));
            var copied = string.Join(
                ", ",
                JobsTestMapping
                    .For(
                        new JobsRelationalTables(fixture.Dialect, HeadlessStorageDefaults.Schema),
                        typeof(TimeJobEntity)
                    )
                    .Table.Columns.Where(column =>
                        !string.Equals(column, id, StringComparison.Ordinal)
                        && !string.Equals(column, generationColumn, StringComparison.Ordinal)
                    )
            );
            var write = () =>
                fixture.ExecuteSqlAsync(
                    $"INSERT INTO {table.Sql} ({id}, {generationColumn}, {copied}) "
                        + $"SELECT @newId, @generation, {copied} FROM {table.Sql} WHERE {id} = @sourceId;",
                    AbortToken,
                    ("@newId", Guid.NewGuid()),
                    ("@generation", generation),
                    ("@sourceId", sourceId)
                );
            await write.Should().ThrowAsync<DbException>();
        }
    }
}
