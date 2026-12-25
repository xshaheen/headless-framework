// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// The seed reconciles the cron definitions one owner declared, matched by their deterministic ids. A row created at
/// runtime, or seeded by another owner sharing the store, is never adopted, rewritten, or deleted.
/// </summary>
public abstract class JobsSeedReconcileConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    // The two owners differ only where the "_" sits, so a prefix match that left "_" as a LIKE wildcard would treat
    // the other owner's rows as this owner's.
    private const string _Owner = "billing_app";
    private const string _OtherOwner = "billing-app";
    private const string _Function = "seed.cleanup";
    private const string _SeededExpression = "0 */5 * * * *";
    private const string _RuntimeExpression = "0 0 * * * *";
    private static readonly byte[] _UsRequest = [.. "{\"region\":\"us\"}"u8];
    private static readonly string _UsHash = _CanonicalHash("{\"region\":\"us\"}");

    [Fact]
    public virtual async Task seed_leaves_a_runtime_row_of_an_attributed_function_unchanged()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-runtime-row", ct);
        var persistence = host.Persistence;
        var runtimeId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(runtimeId, _Function, _RuntimeExpression, NodeDeathPolicy.Retry, ct);

        await _SeedAsync(persistence, _Owner, [(_Function, _SeededExpression)], ct);
        await _SeedAsync(persistence, _Owner, [(_Function, _SeededExpression)], ct);

        var rows = await persistence.GetCronJobsAsync(x => x.Function == _Function, ct);
        var runtime = rows.Should().ContainSingle(x => x.Id == runtimeId).Subject;
        runtime.Expression.Should().Be(_RuntimeExpression, "the seed must not adopt a row it did not create");
        runtime.ScheduleRevision.Should().Be(0);
        runtime.InitIdentifier.Should().BeNull();
        var seeded = rows.Should().ContainSingle(x => x.Id != runtimeId).Subject;
        seeded.Expression.Should().Be(_SeededExpression, "the declared function still gets its own seeded row");
        seeded.InitIdentifier.Should().Be("headless.jobs.seed:billing_app:cron:seed.cleanup");
    }

    [Fact]
    public virtual async Task removing_a_function_deletes_only_this_owners_seeded_row()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-owner-scope", ct);
        var persistence = host.Persistence;

        await _SeedAsync(persistence, _OtherOwner, [(_Function, _SeededExpression)], ct);
        await _SeedAsync(persistence, _Owner, [(_Function, _SeededExpression), ("seed.kept", _SeededExpression)], ct);
        await _SeedAsync(persistence, _Owner, [("seed.kept", _SeededExpression)], ct);

        var rows = await persistence.GetCronJobsAsync(predicate: null, ct);
        rows.Select(x => x.Function)
            .Should()
            .BeEquivalentTo(
                [_Function, "seed.kept"],
                "the other owner's row for the removed function survives and this owner's own row is gone"
            );
    }

    [Fact]
    public virtual async Task seed_keeps_the_rows_of_an_owner_that_differs_only_by_case()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-owner-case", ct);
        var persistence = host.Persistence;
        var upperOwner = _Owner.ToUpperInvariant();

        await _SeedAsync(persistence, upperOwner, [(_Function, _SeededExpression)], ct);
        await _SeedAsync(persistence, _Owner, [("seed.kept", _SeededExpression)], ct);

        var rows = await persistence.GetCronJobsAsync(predicate: null, ct);
        rows.Select(x => x.InitIdentifier)
            .Should()
            .BeEquivalentTo(
                [$"headless.jobs.seed:{upperOwner}:cron:{_Function}", $"headless.jobs.seed:{_Owner}:cron:seed.kept"],
                "a case-insensitive collation must not make one owner's seed delete another owner's rows"
            );
    }

    [Fact]
    public virtual async Task concurrent_seeds_of_one_set_leave_one_row_per_function()
    {
        var ct = AbortToken;
        await using var firstHost = await _PrepareAsync("seed-converge-a", ct);
        await using var secondHost = await fixture.StartPeerHostAsync(
            "seed-converge-b",
            start: false,
            cancellationToken: ct
        );
        (string, string)[] declared =
        [
            ("seed.alpha", _SeededExpression),
            ("seed.beta", _SeededExpression),
            ("seed.gamma", _SeededExpression),
        ];

        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(
                _SeedAsync(firstHost.Persistence, _Owner, declared, ct),
                _SeedAsync(secondHost.Persistence, _Owner, declared, ct)
            );
        }

        var rows = await firstHost.Persistence.GetCronJobsAsync(predicate: null, ct);
        rows.Select(x => x.Function).Should().BeEquivalentTo(["seed.alpha", "seed.beta", "seed.gamma"]);
    }

    [Fact]
    public virtual async Task seed_restores_the_expression_of_a_paused_row_and_keeps_it_paused()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-paused-row", ct);
        var persistence = host.Persistence;
        await _SeedAsync(persistence, _Owner, [(_Function, _RuntimeExpression)], ct);
        var created = (await persistence.GetCronJobsAsync(predicate: null, ct)).Single();
        (await persistence.PauseCronJobAsync(created.Id, FixedInstants.LongPast, ct)).Should().NotBeNull();

        await _SeedAsync(persistence, _Owner, [(_Function, _SeededExpression)], ct);

        var reseeded = (await persistence.GetCronJobsAsync(predicate: null, ct)).Single();
        reseeded.Id.Should().Be(created.Id);
        reseeded.Expression.Should().Be(_SeededExpression);
        reseeded.ScheduleRevision.Should().BeGreaterThan(created.ScheduleRevision);
        reseeded.IsPaused.Should().BeTrue("the seed never writes pause state");
    }

    [Fact]
    public virtual async Task declarations_of_one_function_seed_one_row_each_with_their_declared_values()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-declarations", ct);
        var persistence = host.Persistence;
        byte[] euRequest = [.. "{\"region\":\"eu\"}"u8];
        CronSeedDefinition[] declared =
        [
            _Declaration(
                _Owner,
                "daily-eu",
                "Europe/Berlin",
                euRequest,
                description: "EU report",
                onNodeDeath: NodeDeathPolicy.MarkFailed,
                correlationId: "corr-eu",
                causationId: "cause-eu",
                contractVersion: "2"
            ),
            _Declaration(_Owner, "daily-us", "America/New_York", _UsRequest),
        ];

        await persistence.MigrateDefinedCronJobsAsync(_Owner, declared, ct);
        await persistence.MigrateDefinedCronJobsAsync(_Owner, declared, ct);

        var rows = await persistence.GetCronJobsAsync(predicate: null, ct);
        rows.Should().HaveCount(2, "each declaration is its own definition, even for one function");
        var eu = rows.Should().ContainSingle(x => x.TimeZoneId == "Europe/Berlin").Subject;
        eu.Function.Should().Be(_Function);
        eu.InitIdentifier.Should().Be("headless.jobs.seed:billing_app:decl:daily-eu");
        eu.Request.Should().Equal(euRequest);
        eu.Description.Should().Be("EU report");
        eu.OnNodeDeath.Should().Be(NodeDeathPolicy.MarkFailed);
        eu.CorrelationId.Should().Be("corr-eu");
        eu.CausationId.Should().Be("cause-eu");
        eu.ContractVersion.Should().Be("2");
        var us = rows.Should().ContainSingle(x => x.TimeZoneId == "America/New_York").Subject;
        us.InitIdentifier.Should().Be("headless.jobs.seed:billing_app:decl:daily-us");
        us.Request.Should().Equal(_UsRequest);
        us.OnNodeDeath.Should().Be(NodeDeathPolicy.Retry);
    }

    [Fact]
    public virtual async Task removing_a_declaration_with_a_running_occurrence_retires_it_and_deletes_pending_occurrences()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-retire-running", ct);
        var persistence = host.Persistence;
        var declared = _Declaration(_Owner, "daily-us");
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [declared], ct);
        var beforeSeed = (await persistence.GetCronJobByIdAsync(declared.Id, ct))!;
        JobStatus[] statuses = [JobStatus.Idle, JobStatus.Queued, JobStatus.InProgress, JobStatus.Succeeded];
        Guid[] ids = [.. statuses.Select(_ => Guid.NewGuid())];
        var executionTime = await fixture.ReadStoreUtcNowAsync(ct);
        for (var index = 0; index < statuses.Length; index++)
        {
            await fixture.SeedCronOccurrenceAsync(
                ids[index],
                declared.Id,
                (int)statuses[index],
                "seed-worker",
                NodeDeathPolicy.Retry,
                executionTime.AddMinutes(10),
                executionTime.AddMinutes(index),
                ct
            );
        }

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [], ct);
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [], ct);

        var retired = await persistence.GetCronJobByIdAsync(declared.Id, ct);
        retired.Should().NotBeNull();
        retired!.IsPaused.Should().BeTrue();
        retired.InitIdentifier.Should().Be("headless.jobs.seed:billing_app:retired:decl:daily-us");
        retired.UpdatedAt.Should().BeOnOrAfter(beforeSeed.UpdatedAt);
        var kept = await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == declared.Id, ct);
        kept.Select(x => x.Id).Should().BeEquivalentTo(ids.Skip(2));
        kept.Select(x => x.Status).Should().BeEquivalentTo([JobStatus.InProgress, JobStatus.Succeeded]);
    }

    [Fact]
    public virtual async Task the_next_seed_deletes_a_retired_declaration_after_its_running_occurrence_completes()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-retired-completed", ct);
        var persistence = host.Persistence;
        var declared = _Declaration(_Owner, "daily-us");
        var occurrenceId = await _SeedAndRetireRunningDeclarationAsync(persistence, declared, ct);
        var completed = new JobExecutionState
        {
            JobId = occurrenceId,
            FunctionName = declared.Function,
            Type = JobType.CronJobOccurrence,
            ClaimOwner = "seed-worker",
            ClaimGeneration = 1,
        };
        completed.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await persistence.UpdateCronJobOccurrenceAsync(completed, ct))
            .Should()
            .Be(1, "retirement must keep the occurrence writable by its running worker");

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [], ct);

        (await persistence.GetCronJobByIdAsync(declared.Id, ct)).Should().BeNull();
        (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == declared.Id, ct)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task redeclaring_a_retired_row_restores_and_unpauses_it_even_when_its_schedule_has_not_changed()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-retired-redeclared", ct);
        var persistence = host.Persistence;
        var declared = _Declaration(_Owner, "daily-us");
        await _SeedAndRetireRunningDeclarationAsync(persistence, declared, ct);
        var retired = (await persistence.GetCronJobByIdAsync(declared.Id, ct))!;
        retired.InitIdentifier.Should().Be("headless.jobs.seed:billing_app:retired:decl:daily-us");
        retired.IsPaused.Should().BeTrue();
        var revisionBefore = retired.ScheduleRevision;

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [declared], ct);

        var restored = (await persistence.GetCronJobByIdAsync(declared.Id, ct))!;
        restored.InitIdentifier.Should().Be(declared.Marker);
        restored.IsPaused.Should().BeFalse();
        restored.Expression.Should().Be(declared.Expression);
        restored.ScheduleRevision.Should().Be(revisionBefore + 1);
        restored.ReconciledThroughUtc.Should().Be(default);
        restored.NextDueUtc.Should().Be(default);
    }

    [Fact]
    public virtual async Task culture_only_drift_updates_culture_in_place_without_resetting_schedule_position()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-culture-only-drift", ct);
        var persistence = host.Persistence;
        var initial = CronSeedDefinition.ForCronFunction(
            owner: _Owner,
            function: _Function,
            expression: _SeededExpression,
            onMissedRun: MissedRunPolicy.Coalesce,
            missedRunGraceSeconds: JobsRecoveryDefaults.MissedRunGraceSeconds,
            onOverlap: CronOverlapPolicy.Allow,
            timeZoneId: null,
            contractVersion: JobContract.InitialVersion,
            culture: "fr-FR",
            uiCulture: "ar-EG"
        );
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [initial], ct);

        var reconciledAt = new DateTime(2026, 11, 5, 12, 0, 0, DateTimeKind.Utc);
        var nextDue = new DateTime(2026, 11, 5, 12, 5, 0, DateTimeKind.Utc);
        var seeded = await _EditAndReloadAsync(
            persistence,
            initial.Id,
            row =>
            {
                row.ReconciledThroughUtc = reconciledAt;
                row.NextDueUtc = nextDue;
            },
            ct
        );
        var revisionBefore = seeded.ScheduleRevision;

        var updated = CronSeedDefinition.ForCronFunction(
            owner: _Owner,
            function: _Function,
            expression: _SeededExpression,
            onMissedRun: MissedRunPolicy.Coalesce,
            missedRunGraceSeconds: JobsRecoveryDefaults.MissedRunGraceSeconds,
            onOverlap: CronOverlapPolicy.Allow,
            timeZoneId: null,
            contractVersion: JobContract.InitialVersion,
            culture: "de-DE",
            uiCulture: "ja-JP"
        );

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [updated], ct);

        var after = (await persistence.GetCronJobByIdAsync(initial.Id, ct))!;
        after.Culture.Should().Be("de-DE");
        after.UICulture.Should().Be("ja-JP");
        after.ScheduleRevision.Should().Be(revisionBefore);
        after.ReconciledThroughUtc.Should().Be(reconciledAt);
        after.NextDueUtc.Should().Be(nextDue);
    }

    [Fact]
    public virtual async Task removing_a_declaration_deletes_its_row_and_occurrences_and_nothing_else()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-declaration-removed", ct);
        var persistence = host.Persistence;
        var runtimeId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(runtimeId, _Function, _RuntimeExpression, NodeDeathPolicy.Retry, ct);
        await persistence.MigrateDefinedCronJobsAsync(_OtherOwner, [_Declaration(_OtherOwner, "daily-eu")], ct);
        await persistence.MigrateDefinedCronJobsAsync(
            _Owner,
            [_Declaration(_Owner, "daily-eu"), _Declaration(_Owner, "daily-us")],
            ct
        );
        var removedId = _Declaration(_Owner, "daily-eu").Id;
        await fixture.SeedCronOccurrenceAsync(
            Guid.NewGuid(),
            removedId,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.FarFutureUtc,
            ct
        );

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [_Declaration(_Owner, "daily-us")], ct);

        var rows = await persistence.GetCronJobsAsync(predicate: null, ct);
        rows.Select(x => x.InitIdentifier)
            .Should()
            .BeEquivalentTo(
                [null, "headless.jobs.seed:billing-app:decl:daily-eu", "headless.jobs.seed:billing_app:decl:daily-us"],
                "the runtime row and the other owner's row survive, and only this owner's removed declaration goes"
            );
        rows.Should().ContainSingle(x => x.Id == runtimeId).Which.Expression.Should().Be(_RuntimeExpression);
        (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == removedId, ct)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task an_attribute_cron_and_a_declaration_of_one_function_keep_both_rows()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-attribute-and-declaration", ct);
        var persistence = host.Persistence;
        CronSeedDefinition[] declared =
        [
            CronSeedDefinition.ForCronFunction(
                _Owner,
                _Function,
                _SeededExpression,
                MissedRunPolicy.Coalesce,
                JobsRecoveryDefaults.MissedRunGraceSeconds,
                CronOverlapPolicy.Allow
            ),
            _Declaration(_Owner, _Function),
        ];

        await persistence.MigrateDefinedCronJobsAsync(_Owner, declared, ct);
        await persistence.MigrateDefinedCronJobsAsync(_Owner, declared, ct);

        var rows = await persistence.GetCronJobsAsync(predicate: null, ct);
        rows.Select(x => x.InitIdentifier)
            .Should()
            .BeEquivalentTo(
                [
                    "headless.jobs.seed:billing_app:cron:seed.cleanup",
                    "headless.jobs.seed:billing_app:decl:seed.cleanup",
                ],
                "a declaration keyed like a function lives in its own marker namespace"
            );
    }

    [Fact]
    public virtual async Task renaming_a_declaration_key_replaces_its_row()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-declaration-renamed", ct);
        var persistence = host.Persistence;
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [_Declaration(_Owner, "daily-eu")], ct);

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [_Declaration(_Owner, "daily-europe")], ct);

        var rows = await persistence.GetCronJobsAsync(predicate: null, ct);
        rows.Should()
            .ContainSingle()
            .Which.InitIdentifier.Should()
            .Be("headless.jobs.seed:billing_app:decl:daily-europe");
    }

    [Fact]
    public virtual async Task seed_restores_a_declarations_zone_an_operator_changed()
    {
        var declared = _UsDeclaration(timeZoneId: "America/New_York");
        var (beforeSeed, reseeded) = await _ReseedAfterEditAsync("seed-declaration-zone", declared, x =>
            x.TimeZoneId = "Europe/Berlin"
        );

        reseeded.TimeZoneId.Should().Be("America/New_York", "code wins on the zone");
        reseeded.Expression.Should().Be(_SeededExpression);
        reseeded.ScheduleRevision.Should().Be(beforeSeed.ScheduleRevision + 1);
    }

    [Fact]
    public virtual async Task seed_restores_the_declared_job_and_arguments_of_a_repointed_row()
    {
        var (beforeSeed, reseeded) = await _ReseedAfterEditAsync("seed-declaration-repointed", _UsDeclaration(), x =>
            x.Function = "seed.other"
        );

        beforeSeed.Function.Should().Be("seed.other");
        reseeded.Function.Should().Be(_Function, "code wins on the job a declaration names");
        reseeded.Request.Should().Equal(_UsRequest, "the declared arguments come back with the declared job");
        reseeded.ScheduleRevision.Should().Be(beforeSeed.ScheduleRevision + 1);
    }

    [Fact]
    public virtual async Task concurrent_seeds_restore_a_drifted_declaration_once_and_delete_a_removed_one()
    {
        var ct = AbortToken;
        await using var firstHost = await _PrepareAsync("seed-converge-drift-a", ct);
        await using var secondHost = await fixture.StartPeerHostAsync(
            "seed-converge-drift-b",
            start: false,
            cancellationToken: ct
        );
        var first = firstHost.Persistence;
        var second = secondHost.Persistence;
        var kept = _UsDeclaration();
        var removed = _Declaration(_Owner, "daily-eu", request: _UsRequest, requestHash: _UsHash);
        await first.MigrateDefinedCronJobsAsync(_Owner, [kept, removed], ct);
        var beforeSeed = await _EditAndReloadAsync(first, kept.Id, x => x.Expression = _RuntimeExpression, ct);

        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(
                first.MigrateDefinedCronJobsAsync(_Owner, [kept], ct),
                second.MigrateDefinedCronJobsAsync(_Owner, [kept], ct)
            );
        }

        var rows = await first.GetCronJobsAsync(predicate: null, ct);
        var row = rows.Should().ContainSingle("the removed declaration is gone and the kept one stays").Subject;
        row.Id.Should().Be(kept.Id);
        row.Expression.Should().Be(_SeededExpression);
        row.ScheduleRevision.Should()
            .Be(beforeSeed.ScheduleRevision + 1, "the seed that loses the row lock sees the restored row and skips");
    }

    [Fact]
    public virtual async Task a_runtime_update_without_the_seed_marker_keeps_the_row_seeded()
    {
        var declared = _UsDeclaration();
        // A dashboard form posts the definition without the seed marker.
        var (_, reseeded) = await _ReseedAfterEditAsync("seed-runtime-update-marker", declared, edited =>
        {
            edited.InitIdentifier = null;
            edited.Retries = 4;
        });

        reseeded.InitIdentifier.Should().Be(declared.Marker, "the seed marker belongs to the seed");
        reseeded.Retries.Should().Be(4, "the operator's edit still applies");
    }

    [Fact]
    public virtual async Task seed_restores_a_declarations_expression_and_keeps_the_operators_retries_and_pause()
    {
        var (beforeSeed, reseeded) = await _ReseedAfterEditAsync(
            "seed-declaration-operator-edit",
            _UsDeclaration(),
            edited =>
            {
                edited.Expression = _RuntimeExpression;
                edited.Retries = 7;
                edited.RetryDelays =
                [
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5),
                ];
            },
            beforeEdit: async (persistence, id, ct) =>
                (await persistence.PauseCronJobAsync(id, FixedInstants.LongPast, ct)).Should().NotBeNull()
        );

        reseeded.Expression.Should().Be(_SeededExpression, "code wins on the expression");
        reseeded.ScheduleRevision.Should().Be(beforeSeed.ScheduleRevision + 1);
        reseeded.Retries.Should().Be(7, "retries are written only when the definition is created");
        reseeded
            .RetryDelays.Should()
            .Equal(
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5)
            );
        reseeded.IsPaused.Should().BeTrue("the seed never writes pause state");
        reseeded.Request.Should().Equal(_UsRequest);
    }

    [Fact]
    public virtual async Task changed_declared_arguments_rewrite_the_payload_and_version_once()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-declaration-arguments", ct);
        var persistence = host.Persistence;
        var original = _UsDeclaration();
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [original], ct);
        var created = (await persistence.GetCronJobByIdAsync(original.Id, ct))!;
        byte[] eastRequest = [.. "{\"region\":\"us-east\"}"u8];
        var changed = _Declaration(
            _Owner,
            "daily-us",
            request: eastRequest,
            contractVersion: "2",
            requestHash: _CanonicalHash("{\"region\":\"us-east\"}")
        );

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [changed], ct);

        var rewritten = (await persistence.GetCronJobByIdAsync(original.Id, ct))!;
        rewritten.Request.Should().Equal(eastRequest, "code wins on the arguments");
        rewritten.ContractVersion.Should().Be("2", "the payload and its version are rewritten together");
        rewritten.ScheduleRevision.Should().Be(created.ScheduleRevision + 1);
        rewritten.Expression.Should().Be(_SeededExpression);

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [changed], ct);

        var unchanged = (await persistence.GetCronJobByIdAsync(original.Id, ct))!;
        unchanged
            .ScheduleRevision.Should()
            .Be(rewritten.ScheduleRevision, "the restored arguments match the declaration");
        unchanged.UpdatedAt.Should().Be(rewritten.UpdatedAt);
    }

    [Fact]
    public virtual async Task the_same_arguments_written_compressed_and_reordered_are_not_rewritten()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-declaration-canonical", ct);
        var persistence = host.Persistence;
        // Another host's writer: indented, members in another order, then compressed.
        var compressed = JobsHelper.CreateJobRequest<byte[]>(
            [.. "{\n  \"zone\": \"America/New_York\",\n  \"region\": \"us\"\n}"u8],
            new JobsRequestSerializationOptions { UseGZipCompression = true }
        );
        var hash = _CanonicalHash("{\"region\":\"us\",\"zone\":\"America/New_York\"}");
        var first = _Declaration(_Owner, "daily-us", request: compressed, requestHash: hash);
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [first], ct);
        var stored = (await persistence.GetCronJobByIdAsync(first.Id, ct))!;
        byte[] plain = [.. "{\"region\":\"us\",\"zone\":\"America/New_York\"}"u8];

        await persistence.MigrateDefinedCronJobsAsync(
            _Owner,
            [_Declaration(_Owner, "daily-us", request: plain, requestHash: hash)],
            ct
        );

        var reseeded = (await persistence.GetCronJobByIdAsync(first.Id, ct))!;
        reseeded.Request.Should().Equal(compressed, "the same arguments compare equal however they were written");
        reseeded.ScheduleRevision.Should().Be(stored.ScheduleRevision);
    }

    [Fact]
    public virtual async Task a_changed_contract_version_with_unchanged_arguments_is_rewritten_once()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-declaration-version", ct);
        var persistence = host.Persistence;
        var original = _UsDeclaration();
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [original], ct);
        var created = (await persistence.GetCronJobByIdAsync(original.Id, ct))!;
        var bumped = _UsDeclaration(contractVersion: "2");

        await persistence.MigrateDefinedCronJobsAsync(_Owner, [bumped], ct);
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [bumped], ct);

        var relabelled = (await persistence.GetCronJobByIdAsync(original.Id, ct))!;
        relabelled.ContractVersion.Should().Be("2");
        relabelled.Request.Should().Equal(_UsRequest);
        relabelled.ScheduleRevision.Should().Be(created.ScheduleRevision + 1, "only the first seed finds drift");
    }

    [Fact]
    public virtual async Task a_stored_payload_that_is_not_json_is_overwritten_without_failing_the_seed()
    {
        var (beforeSeed, restored) = await _ReseedAfterEditAsync("seed-declaration-corrupt", _UsDeclaration(), x =>
            x.Request = [0x7b, 0xff, 0x00]
        );

        restored.Request.Should().Equal(_UsRequest);
        restored.ScheduleRevision.Should().Be(beforeSeed.ScheduleRevision + 1);
    }

    [Fact]
    public virtual async Task an_attribute_cron_rows_payload_and_version_are_never_rewritten()
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync("seed-attribute-payload", ct);
        var persistence = host.Persistence;
        await _SeedAsync(persistence, _Owner, [(_Function, _SeededExpression)], ct);
        var row = (await persistence.GetCronJobsAsync(predicate: null, ct)).Single();
        byte[] editedRequest = [.. "{\"edited\":true}"u8];
        var beforeSeed = await _EditAndReloadAsync(
            persistence,
            row.Id,
            edited =>
            {
                edited.Request = editedRequest;
                edited.ContractVersion = "9";
            },
            ct
        );

        await _SeedAsync(persistence, _Owner, [(_Function, _SeededExpression)], ct);

        var reseeded = (await persistence.GetCronJobByIdAsync(row.Id, ct))!;
        reseeded.Request.Should().Equal(editedRequest, "an attribute cron declares no arguments to restore");
        reseeded.ContractVersion.Should().Be("9");
        reseeded.ScheduleRevision.Should().Be(beforeSeed.ScheduleRevision);
    }

    private Task<StartedJobsHost> _PrepareAsync(string nodeId, CancellationToken cancellationToken) =>
        fixture.StartHostAsync(nodeId, start: false, cancellationToken: cancellationToken);

    private async Task<(CronJobEntity BeforeSeed, CronJobEntity Reseeded)> _ReseedAfterEditAsync(
        string nodeId,
        CronSeedDefinition declared,
        Action<CronJobEntity> mutate,
        Func<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>, Guid, CancellationToken, Task>? beforeEdit = null
    )
    {
        var ct = AbortToken;
        await using var host = await _PrepareAsync(nodeId, ct);
        var persistence = host.Persistence;
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [declared], ct);
        if (beforeEdit is not null)
        {
            await beforeEdit(persistence, declared.Id, ct);
        }

        var beforeSeed = await _EditAndReloadAsync(persistence, declared.Id, mutate, ct);
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [declared], ct);
        return (beforeSeed, (await persistence.GetCronJobByIdAsync(declared.Id, ct))!);
    }

    private async Task<Guid> _SeedAndRetireRunningDeclarationAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> persistence,
        CronSeedDefinition declared,
        CancellationToken cancellationToken
    )
    {
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [declared], cancellationToken);
        var occurrenceId = Guid.NewGuid();
        var executionTime = await fixture.ReadStoreUtcNowAsync(cancellationToken);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            declared.Id,
            (int)JobStatus.InProgress,
            "seed-worker",
            NodeDeathPolicy.Retry,
            executionTime.AddMinutes(10),
            executionTime,
            cancellationToken
        );
        // Removing the declaration while its run is in progress retires the row.
        await persistence.MigrateDefinedCronJobsAsync(_Owner, [], cancellationToken);
        return occurrenceId;
    }

    private static async Task<CronJobEntity> _EditAndReloadAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> persistence,
        Guid id,
        Action<CronJobEntity> mutate,
        CancellationToken cancellationToken
    )
    {
        var edited = (await persistence.GetCronJobByIdAsync(id, cancellationToken))!;
        mutate(edited);
        (await persistence.UpdateCronJobsAsync([edited], cancellationToken)).Should().Be(1);
        return (await persistence.GetCronJobByIdAsync(id, cancellationToken))!;
    }

    // The canonical-hash contract of a seed entry, computed here from hand-written canonical JSON rather than by the
    // code under test.
    private static string _CanonicalHash(string canonicalJson) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));

    private static CronSeedDefinition _UsDeclaration(
        string? timeZoneId = null,
        string contractVersion = JobContract.InitialVersion
    ) =>
        _Declaration(
            _Owner,
            "daily-us",
            timeZoneId: timeZoneId,
            request: _UsRequest,
            contractVersion: contractVersion,
            requestHash: _UsHash
        );

    private static CronSeedDefinition _Declaration(
        string owner,
        string key,
        string? timeZoneId = null,
        byte[]? request = null,
        string? description = null,
        NodeDeathPolicy onNodeDeath = NodeDeathPolicy.Retry,
        string? correlationId = null,
        string? causationId = null,
        string contractVersion = JobContract.InitialVersion,
        string? requestHash = null
    ) =>
        CronSeedDefinition.ForDeclaration(
            owner,
            key,
            _Function,
            _SeededExpression,
            MissedRunPolicy.Coalesce,
            JobsRecoveryDefaults.MissedRunGraceSeconds,
            CronOverlapPolicy.Allow,
            requestHash ?? _CanonicalHash(request is null ? "" : Encoding.UTF8.GetString(request)),
            contractVersion: contractVersion,
            timeZoneId: timeZoneId,
            request: request,
            description: description,
            onNodeDeath: onNodeDeath,
            correlationId: correlationId,
            causationId: causationId
        );

    private static Task _SeedAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> persistence,
        string owner,
        (string Function, string Expression)[] declared,
        CancellationToken cancellationToken
    ) =>
        persistence.MigrateDefinedCronJobsAsync(
            owner,
            [
                .. declared.Select(x =>
                    CronSeedDefinition.ForCronFunction(
                        owner,
                        x.Function,
                        x.Expression,
                        MissedRunPolicy.Coalesce,
                        JobsRecoveryDefaults.MissedRunGraceSeconds,
                        CronOverlapPolicy.Allow
                    )
                ),
            ],
            cancellationToken
        );
}
