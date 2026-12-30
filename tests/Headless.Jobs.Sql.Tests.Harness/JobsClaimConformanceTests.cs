// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Provider-neutral native claim behavior exercised exclusively through production registration.</summary>
public abstract class JobsClaimConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    // The store's own page size is private to its claim path, so the facts about the page boundary restate it.
    private const int _CandidatePageSize = 1000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task reseeding_after_restart_preserves_the_stored_payload_contract(bool changeExpression)
    {
        var ct = AbortToken;
        var seed = CronSeedDefinition.ForCronFunction(
            JobsSeedId.DefaultOwner,
            "seeded.contract",
            "* * * * *",
            MissedRunPolicy.Skip,
            60,
            CronOverlapPolicy.Allow,
            contractVersion: "1"
        );
        Guid definitionId;
        await using (var host = await fixture.StartHostAsync("seed-v1", start: false, cancellationToken: ct))
        {
            await host.Persistence.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, [seed], ct);
            definitionId = (await host.Persistence.GetAllCronJobExpressionsAsync(ct)).Single().Id;
            var definition = (await host.Persistence.GetCronJobByIdAsync(definitionId, ct))!;
            definition.Request = [1, 2, 3];
            await host.Persistence.UpdateCronJobsAsync([definition], ct);
        }

        await using var restarted = await fixture.StartPeerHostAsync("seed-v2", start: false, cancellationToken: ct);
        var restartedProvider = restarted.Persistence;
        var upgradedSeed = seed with
        {
            ContractVersion = "2",
            Expression = changeExpression ? "*/2 * * * *" : seed.Expression,
        };
        await restartedProvider.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [
                upgradedSeed,
                CronSeedDefinition.ForCronFunction(
                    JobsSeedId.DefaultOwner,
                    "new.contract",
                    upgradedSeed.Expression,
                    MissedRunPolicy.Skip,
                    60,
                    CronOverlapPolicy.Allow,
                    contractVersion: "2"
                ),
            ],
            ct
        );

        var stored = (await restartedProvider.GetCronJobByIdAsync(definitionId, ct))!;
        stored.Function.Should().Be(seed.Function);
        stored.ContractVersion.Should().Be("1");
        stored.Request.Should().Equal(1, 2, 3);
        stored.Expression.Should().Be(upgradedSeed.Expression);
        (await restartedProvider.GetAllCronJobExpressionsAsync(ct))
            .Single(x => string.Equals(x.Function, "new.contract", StringComparison.Ordinal))
            .ContractVersion.Should()
            .Be("2");

        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = definitionId,
            ScheduledAt = FixedInstants.FarFuture,
        };
        await restartedProvider.InsertCronJobOccurrencesAsync([occurrence], ct);
        var storedOccurrence = (
            await restartedProvider.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence.Id, ct)
        ).Single();
        storedOccurrence.Function.Should().Be(seed.Function);
        storedOccurrence.ContractVersion.Should().Be("1");
        (await restartedProvider.GetCronJobOccurrenceRequestAsync(occurrence.Id, ct)).Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("replacement-lineage")]
    public virtual async Task ordinary_job_edits_preserve_captured_lineage(string? incomingLineage)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("lineage-edits", start: false, cancellationToken: ct);
        var provider = host.Persistence;
        var timeJob = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "causal.time",
            CorrelationId = "root",
            CausationId = "parent",
            TenantId = "tenant",
        };
        await provider.AddTimeJobsAsync([timeJob], ct);
        await provider.UpdateTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = timeJob.Id,
                    Function = timeJob.Function,
                    Description = "Edited in dashboard",
                    Retries = 4,
                    CorrelationId = incomingLineage,
                    CausationId = incomingLineage,
                },
            ],
            ct
        );
        var storedTime = (await provider.GetTimeJobByIdAsync(timeJob.Id, ct))!;
        storedTime.Description.Should().Be("Edited in dashboard");
        storedTime.Retries.Should().Be(4);
        storedTime.CorrelationId.Should().Be("root");
        storedTime.CausationId.Should().Be("parent");
        storedTime.TenantId.Should().Be("tenant");

        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "causal.cron",
            Expression = "* * * * *",
            CorrelationId = "root",
            CausationId = "parent",
        };
        await provider.InsertCronJobsAsync([definition], ct);
        foreach (var atomic in new[] { false, true })
        {
            var edit = new CronJobEntity
            {
                Id = definition.Id,
                Function = definition.Function,
                Expression = definition.Expression,
                Description = atomic ? "Atomic dashboard edit" : "Generic dashboard edit",
                Retries = atomic ? 5 : 4,
                CorrelationId = incomingLineage,
                CausationId = incomingLineage,
            };
            if (atomic)
            {
                var result = await provider.UpdateCronJobsAtomicallyAsync(
                    [new(edit, definition.ScheduleRevision, null)],
                    FixedInstants.LongPast,
                    ct
                );
                result.Should().ContainSingle();
                result![0].CorrelationId.Should().Be("root");
                result[0].CausationId.Should().Be("parent");
            }
            else
            {
                (await provider.UpdateCronJobsAsync([edit], ct)).Should().Be(1);
            }

            var storedCron = (await provider.GetCronJobByIdAsync(definition.Id, ct))!;
            storedCron.Description.Should().Be(edit.Description);
            storedCron.Retries.Should().Be(edit.Retries);
            storedCron.CorrelationId.Should().Be("root");
            storedCron.CausationId.Should().Be("parent");
            var occurrence = new CronJobOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CronJobId = definition.Id,
                ScheduledAt = FixedInstants.FarFuture.AddHours(atomic ? 2 : 1),
            };
            await provider.InsertCronJobOccurrencesAsync([occurrence], ct);
            var storedOccurrence = (
                await provider.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence.Id, ct)
            ).Single();
            storedOccurrence.CorrelationId.Should().Be("root");
            storedOccurrence.CausationId.Should().Be("parent");
        }
    }

    [Fact]
    public virtual async Task cron_materialization_ignores_stale_caller_tuple_and_restart_claims_its_snapshot()
    {
        var ct = AbortToken;
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "snapshot.v1",
            ContractVersion = "1",
            Expression = "* * * * *",
            Request = [1, 2, 3],
            CorrelationId = "business-root",
            CausationId = "business-cause",
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = definition.Id,
            Function = "stale.caller",
            ContractVersion = "obsolete",
            Request = [9],
            ScheduledAt = FixedInstants.FarFuture,
        };
        await using (var host = await fixture.StartHostAsync("tuple-before-restart", ct))
        {
            await host.Persistence.InsertCronJobsAsync([definition], ct);
            await host.Persistence.InsertCronJobOccurrencesAsync([occurrence], ct);
            occurrence.Function.Should().Be("snapshot.v1");
            occurrence.ContractVersion.Should().Be("1");
            occurrence.Request.Should().Equal(1, 2, 3);

            definition.Function = "snapshot.v2";
            definition.ContractVersion = "2";
            definition.Request = [4, 5, 6];
            definition.CorrelationId = "later-root";
            await host.Persistence.UpdateCronJobsAsync([definition], ct);
        }

        await using var restarted = await fixture.StartPeerHostAsync("tuple-after-restart", ct);
        var provider = restarted.Persistence;
        var dispatch = new JobManagerDispatchContext(definition.Id)
        {
            FunctionName = definition.Function,
            Expression = definition.Expression,
            ScheduleRevision = definition.ScheduleRevision,
            NextCronOccurrence = new NextCronOccurrence(occurrence.Id, occurrence.CreatedAt),
        };
        var queued = (
            await provider.QueueCronJobOccurrencesAsync((occurrence.ScheduledAt, [dispatch]), ct).ToArrayAsync(ct)
        )
            .Should()
            .ContainSingle()
            .Subject;
        queued.Function.Should().Be("snapshot.v1");
        queued.ContractVersion.Should().Be("1");
        queued.Request.Should().Equal(1, 2, 3);

        var acquired = (await provider.AcquireImmediateCronOccurrencesAsync([occurrence.Id], ct))
            .Should()
            .ContainSingle()
            .Subject;
        acquired.Function.Should().Be("snapshot.v1");
        acquired.ContractVersion.Should().Be("1");
        acquired.Request.Should().Equal(1, 2, 3);
        acquired.CorrelationId.Should().Be("business-root");
        acquired.CausationId.Should().Be("business-cause");
        acquired.TenantId.Should().BeNull();
        acquired.CronJob.Function.Should().Be("snapshot.v2");
        (await provider.GetCronJobOccurrenceRequestAsync(occurrence.Id, ct)).Should().Equal(1, 2, 3);

        // Simulate a started attempt lost with the prior host. The recovered row must keep its original
        // executable tuple while the independently persisted retry budget advances.
        await using (
            var context = await restarted.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct)
        )
        {
            await context
                .Set<CronJobOccurrenceEntity>()
                .Where(x => x.Id == occurrence.Id)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(x => x.Lease.ExpiresAt, FixedInstants.LongPast)
                            .SetProperty(x => x.ScheduledAt, FixedInstants.LongPast)
                            .SetProperty(x => x.RetryCount, 2),
                    ct
                );
        }

        (await provider.ReclaimStalledCronJobOccurrencesAsync(ct)).Total.Should().Be(1);
        var retry = (await provider.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct))
            .Should()
            .ContainSingle()
            .Subject;
        retry.Function.Should().Be("snapshot.v1");
        retry.ContractVersion.Should().Be("1");
        retry.Request.Should().Equal(1, 2, 3);
        retry.RetryCount.Should().Be(3);
        retry.CorrelationId.Should().Be("business-root");
        retry.CausationId.Should().Be("business-cause");
    }

    [Fact]
    public virtual async Task contract_columns_preserve_ordinal_case_and_reject_invalid_new_writes()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("contract-columns", ct);
        var provider = host.Persistence;
        var lower = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "case.name",
            ContractVersion = "vOne",
        };
        var upper = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "Case.Name",
            ContractVersion = "VOne",
        };
        var supplementary = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = string.Concat(Enumerable.Repeat("🚀", JobContract.NameMaxLength / 2)),
            ContractVersion = JobContract.InitialVersion,
        };
        await provider.AddTimeJobsAsync([lower, upper, supplementary], ct);
        var roundTrip = await provider.GetTimeJobByIdAsync(supplementary.Id, ct);
        roundTrip.Should().NotBeNull();
        roundTrip!.Function.Should().Be(supplementary.Function);
        roundTrip.Request.Should().BeNull();
        (await provider.GetTimeJobsAsync(x => x.Function == "case.name", ct))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(lower.Id);
        (await provider.GetTimeJobsAsync(x => x.ContractVersion == "VOne", ct))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(upper.Id);

        foreach (var table in new[] { "TimeJobs", "CronJobs", "CronJobOccurrences" })
        {
            var columns = await fixture.ReadColumnsAsync(HeadlessStorageDefaults.Schema, table, ct);
            var function = columns[fixture.JobsTable("Function")];
            var version = columns[fixture.JobsTable("ContractVersion")];
            version.IsNullable.Should().BeFalse();
            version.Default.Should().BeNull();

            if (function.MaxLength is not null)
            {
                function.MaxLength.Should().Be(JobContract.NameMaxLength);
                version.MaxLength.Should().Be(JobContract.VersionMaxLength);
            }
        }

        // Inspect and exercise the real table without the store's parameter validation.
        var timeJobColumns = await fixture.ReadColumnsAsync(HeadlessStorageDefaults.Schema, "TimeJobs", ct);
        var idColumn = fixture.Dialect.Quote(fixture.JobsTable("Id"));
        var versionColumn = fixture.Dialect.Quote(fixture.JobsTable("ContractVersion"));
        var copiedColumns = timeJobColumns
            .Keys.Select(column => fixture.Dialect.Quote(column))
            .Where(column =>
                !string.Equals(column, idColumn, StringComparison.Ordinal)
                && !string.Equals(column, versionColumn, StringComparison.Ordinal)
            )
            .ToArray();
        var omittedVersion = () =>
            fixture.ExecuteSqlAsync(
                $"INSERT INTO {fixture.QualifiedTimeJobsTable} ({idColumn}, {string.Join(", ", copiedColumns)}) "
                    + $"SELECT @targetId, {string.Join(", ", copiedColumns)} FROM {fixture.QualifiedTimeJobsTable} WHERE {idColumn} = @sourceId",
                ct,
                ("@sourceId", lower.Id),
                ("@targetId", Guid.NewGuid())
            );
        await omittedVersion.Should().ThrowAsync<DbException>();

        var nullVersion = () =>
            fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET {versionColumn} = NULL WHERE {idColumn} = @sourceId",
                ct,
                ("@sourceId", lower.Id)
            );
        await nullVersion.Should().ThrowAsync<DbException>();

        foreach (var invalid in new[] { "", " ", "v1 ", new string('x', JobContract.VersionMaxLength + 1) })
        {
            var rejectedId = Guid.NewGuid();
            var write = () =>
                provider.AddTimeJobsAsync(
                    [
                        new TimeJobEntity
                        {
                            Id = rejectedId,
                            Function = "invalid",
                            ContractVersion = invalid,
                        },
                    ],
                    ct
                );
            (await write.Should().ThrowAsync<ArgumentException>())
                .Which.Message.Should()
                .Contain("Job contract identities");
            (await provider.GetTimeJobByIdAsync(rejectedId, ct)).Should().BeNull();
        }
    }

    [Fact]
    public virtual async Task materialized_cron_request_survives_parent_payload_edit_and_provider_restart()
    {
        var ct = AbortToken;
        var cronId = Guid.NewGuid();
        byte[] originalRequest = [123, 34, 118, 34, 58, 49, 125];
        byte[] replacementRequest = [123, 34, 118, 34, 58, 50, 125];
        Guid occurrenceId;

        await using (var host = await fixture.StartHostAsync("snapshot-before-restart", ct))
        {
            await fixture.SeedCronJobAsync(cronId, "snapshot", "* * * * *", NodeDeathPolicy.Retry, ct);
            (
                await fixture.ExecuteSqlAsync(
                    $"UPDATE {fixture.QualifiedCronJobsTable} SET \"Request\" = @request WHERE \"Id\" = @id",
                    ct,
                    ("@request", originalRequest),
                    ("@id", cronId)
                )
            )
                .Should()
                .Be(1);
            var context = new JobManagerDispatchContext(cronId) { FunctionName = "snapshot", Expression = "* * * * *" };
            var occurrences = await host
                .Persistence.QueueCronJobOccurrencesAsync((FixedInstants.FarFuture, [context]), ct)
                .ToArrayAsync(ct);
            occurrenceId = occurrences.Should().ContainSingle().Subject.Id;
            (await host.Persistence.GetCronJobOccurrenceRequestAsync(occurrenceId, ct)).Should().Equal(originalRequest);
        }

        // Change only the persisted parent payload after materialization; no identity or version edit can
        // explain a different pending execution request, and a fresh host cannot hide it in an identity map.
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedCronJobsTable} SET \"Request\" = @request WHERE \"Id\" = @id",
                ct,
                ("@request", replacementRequest),
                ("@id", cronId)
            )
        )
            .Should()
            .Be(1);
        await using var restartedHost = await fixture.StartPeerHostAsync("snapshot-after-restart", ct);
        (await restartedHost.Persistence.GetCronJobOccurrenceRequestAsync(occurrenceId, ct))
            .Should()
            .Equal(originalRequest);
    }

    [Fact]
    public virtual async Task synchronized_workers_claim_disjoint_time_job_roots_and_complete_descendant_stamps()
    {
        var ct = AbortToken;
        await using var firstHost = await fixture.StartHostAsync("claim-a", ct);
        await using var secondHost = await fixture.StartPeerHostAsync("claim-b", ct);
        var (first, second) = (firstHost.Persistence, secondHost.Persistence);

        // Inserted far in the future so both concurrent peeks always see all 101 roots without racing the 1-second
        // peek window, then made due in the past without touching UpdatedAt so both workers' direct claims accept them
        // regardless of machine speed.
        var scheduledAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var roots = Enumerable.Range(0, 101).Select(_ => JobsClaimTrees.Create(scheduledAt)).ToArray();
        await first.AddTimeJobsAsync(roots, ct);

        // Each node peeks concurrently through its own provider so both cover the same snapshot without sharing objects.
        var candidateSnapshots = await Task.WhenAll(
            first.GetEarliestTimeJobsAsync(ct),
            second.GetEarliestTimeJobsAsync(ct)
        );
        var (firstCandidates, secondCandidates) = (candidateSnapshots[0].Jobs, candidateSnapshots[1].Jobs);
        firstCandidates.Should().HaveCount(101);
        secondCandidates.Select(x => x.Id).Should().BeEquivalentTo(firstCandidates.Select(x => x.Id));

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(-10)} WHERE \"ScheduledAt\" IS NOT NULL;",
            ct
        );

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClaim = _AfterGateAsync(gate.Task, () =>
            first.QueueTimeJobsAsync(firstCandidates, ct).ToArrayAsync(ct)
        );
        var secondClaim = _AfterGateAsync(gate.Task, () =>
            second.QueueTimeJobsAsync(secondCandidates, ct).ToArrayAsync(ct)
        );
        gate.SetResult();
        var claims = await Task.WhenAll(firstClaim, secondClaim);

        claims.Should().Contain(x => x.Length > 0);
        var initiallyClaimedIds = claims.SelectMany(x => x).Select(x => x.Id).ToHashSet();
        // Sweeps the tail neither worker attempted (the claim batch is capped below the candidate count).
        var remainingCandidates = firstCandidates.Where(x => !initiallyClaimedIds.Contains(x.Id)).ToArray();
        var followUp = await first.QueueTimeJobsAsync(remainingCandidates, ct).ToArrayAsync(ct);
        var claimedRoots = claims.SelectMany(x => x).Concat(followUp).ToArray();
        claimedRoots.Should().OnlyHaveUniqueItems(x => x.Id);
        claimedRoots.Should().HaveCount(101);
        var claimedRootIds = claimedRoots.Select(x => x.Id).ToHashSet();
        foreach (var root in roots.Where(x => claimedRootIds.Contains(x.Id)))
        {
            await fixture.AssertDescendantsShareLeaseAsync(root, ct);
        }
    }

    /// <summary>
    /// An immediate acquire takes every due row it is given in one call, however many: a batch add hands it all its
    /// due-now jobs, and each candidate binds its id and version token, so a single grant statement for 1100 rows would
    /// exceed SQL Server's 2100 parameters per request and fail after the batch was committed.
    /// </summary>
    [Fact]
    public virtual async Task immediate_acquire_takes_a_batch_larger_than_one_statement_can_bind()
    {
        const int batchSize = 1100;
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("immediate-batch", ct);
        var persistence = host.Persistence;

        var timeJobs = Enumerable
            .Range(0, batchSize)
            .Select(_ => new TimeJobEntity { Id = Guid.NewGuid(), Function = "immediate-batch" })
            .ToArray();
        await persistence.AddTimeJobsAsync(timeJobs, ct);

        var acquiredTimeJobs = await persistence.AcquireImmediateTimeJobsAsync([.. timeJobs.Select(x => x.Id)], ct);
        // Sorted, because BeEquivalentTo compares every pair of a list this long.
        acquiredTimeJobs.Select(x => x.Id).Order().Should().Equal(timeJobs.Select(x => x.Id).Order());
        acquiredTimeJobs.Should().OnlyContain(x => x.Lease.State == RowLeaseState.Active);

        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "immediate-batch", "* * * * *", NodeDeathPolicy.Retry, ct);
        var occurrenceIds = await _SeedIdleCronOccurrencesAsync(cronId, batchSize, FixedInstants.LongPast, ct);

        var acquiredOccurrences = await persistence.AcquireImmediateCronOccurrencesAsync(occurrenceIds, ct);
        acquiredOccurrences.Select(x => x.Id).Order().Should().Equal(occurrenceIds.Order());
        acquiredOccurrences.Should().OnlyContain(x => x.Lease.State == RowLeaseState.Active);
    }

    [Fact]
    public virtual async Task synchronized_workers_claim_disjoint_fallback_cron_occurrences()
    {
        var ct = AbortToken;
        await using var firstHost = await fixture.StartHostAsync("cron-a", ct);
        await using var secondHost = await fixture.StartPeerHostAsync("cron-b", ct);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "fallback", "* * * * *", NodeDeathPolicy.Retry, ct);
        await _SeedIdleCronOccurrencesAsync(cronId, 101, FixedInstants.LongPast, ct);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClaim = _AfterGateAsync(gate.Task, () =>
            firstHost.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct)
        );
        var secondClaim = _AfterGateAsync(gate.Task, () =>
            secondHost.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct)
        );
        gate.SetResult();
        var claims = await Task.WhenAll(firstClaim, secondClaim);

        claims.Should().Contain(x => x.Length > 0);
        var followUp = await firstHost.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        var claimedOccurrences = claims.SelectMany(x => x).Concat(followUp).ToArray();
        claimedOccurrences.Should().OnlyHaveUniqueItems(x => x.Id);
        claimedOccurrences.Should().HaveCount(101);
    }

    [Fact]
    public virtual async Task expired_existing_cron_claim_reclaims_under_every_node_death_policy()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("policy-a", ct);
        var scheduledAt = (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(1);
        var expired = FixedInstants.LongPast;
        var results = new Dictionary<NodeDeathPolicy, int>();
        foreach (var policy in Enum.GetValues<NodeDeathPolicy>())
        {
            var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
            await fixture.SeedCronJobAsync(cronId, policy.ToString(), "* * * * *", policy, ct);
            await fixture.SeedCronOccurrenceAsync(
                occurrenceId,
                cronId,
                (int)JobStatus.Queued,
                "old@1",
                policy,
                expired,
                scheduledAt.AddSeconds((int)policy),
                ct
            );
            var context = new JobManagerDispatchContext(cronId)
            {
                FunctionName = policy.ToString(),
                Expression = "* * * * *",
                OnNodeDeath = policy,
                NextCronOccurrence = new NextCronOccurrence(occurrenceId, FixedInstants.LongPast),
            };
            results[policy] = await host
                .Persistence.QueueCronJobOccurrencesAsync((scheduledAt.AddSeconds((int)policy), [context]), ct)
                .CountAsync(ct);
        }

        // The occurrence never started, so its policy cannot make a reclaim run it twice.
        results.Should().AllSatisfy(result => result.Value.Should().Be(1, $"{result.Key} must be reclaimable"));
    }

    [Fact]
    public virtual async Task direct_cron_claim_applies_the_full_acquire_predicate_matrix()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("direct-matrix-a", ct);
        var persistence = host.Persistence;

        var now = await fixture.ReadStoreUtcNowAsync(ct);
        var scheduledAt = now.AddMinutes(1);
        var expired = now.AddMinutes(-1);
        var live = now.AddMinutes(5);
        var ownerProbeCronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(ownerProbeCronId, "owner_probe", "* * * * *", NodeDeathPolicy.Retry, ct);
        var ownerProbe = await persistence
            .QueueCronJobOccurrencesAsync(
                (
                    scheduledAt,
                    [
                        new JobManagerDispatchContext(ownerProbeCronId)
                        {
                            FunctionName = "owner_probe",
                            Expression = "* * * * *",
                        },
                    ]
                ),
                ct
            )
            .ToArrayAsync(ct);
        var currentOwner = ownerProbe.Should().ContainSingle().Which.Lease.Holder;
        currentOwner.Should().NotBeNullOrWhiteSpace();

        DirectClaimCase[] cases =
        [
            new("idle_unleased", JobStatus.Idle, null, NodeDeathPolicy.Retry, null, true),
            new("queued_unleased", JobStatus.Queued, "old@1", NodeDeathPolicy.Retry, null, true),
            new("expired_retry", JobStatus.Queued, "old@2", NodeDeathPolicy.Retry, expired, true),
            new("same_owner_live", JobStatus.Queued, currentOwner, NodeDeathPolicy.Skip, live, true),
            new("foreign_live", JobStatus.Queued, "foreign@1", NodeDeathPolicy.Retry, live, false),
            new("expired_mark_failed", JobStatus.Queued, "old@3", NodeDeathPolicy.MarkFailed, expired, true),
            new("expired_skip", JobStatus.Queued, "old@4", NodeDeathPolicy.Skip, expired, true),
            new("in_progress_unleased", JobStatus.InProgress, null, NodeDeathPolicy.Retry, null, false),
        ];

        var contexts = new List<JobManagerDispatchContext>();
        var expectedIds = new HashSet<Guid>();
        foreach (var testCase in cases)
        {
            var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
            await fixture.SeedCronJobAsync(cronId, testCase.Function, "* * * * *", testCase.Policy, ct);
            await fixture.SeedCronOccurrenceAsync(
                occurrenceId,
                cronId,
                (int)testCase.Status,
                testCase.OwnerId,
                testCase.Policy,
                testCase.LockedUntil,
                scheduledAt,
                ct
            );
            contexts.Add(
                new JobManagerDispatchContext(cronId)
                {
                    FunctionName = testCase.Function,
                    Expression = "* * * * *",
                    OnNodeDeath = testCase.Policy,
                    NextCronOccurrence = new NextCronOccurrence(occurrenceId, now.AddMinutes(-5)),
                }
            );
            if (testCase.ShouldClaim)
            {
                expectedIds.Add(occurrenceId);
            }
        }

        var claims = await persistence.QueueCronJobOccurrencesAsync((scheduledAt, [.. contexts]), ct).ToArrayAsync(ct);

        claims.Select(x => x.Id).Should().BeEquivalentTo(expectedIds);
        foreach (var claim in claims)
        {
            claim.Lease.State.Should().Be(RowLeaseState.Active);
            claim.Lease.Holder.Should().Be(currentOwner);
            claim.Lease.ExpiresAt.Should().BeAfter(now);
        }
    }

    /// <summary>
    /// A matching token does not make a row claimable. Each candidate carries its row's exact stored token, so only
    /// the acquire predicate and the due test separate the rows the claimer may take from the ones running, finished,
    /// leased elsewhere, or not yet due. A row is due once its ScheduledAt is at most one second past the store's
    /// clock; the node's clock runs five seconds ahead here, so a row it alone thinks is due must still be refused.
    /// Both strategies must hold the same contract.
    /// </summary>
    [Fact]
    public virtual async Task direct_time_job_claim_applies_the_full_acquire_predicate_matrix()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "direct-tj-matrix",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromMinutes(10), ct),
            cancellationToken: ct
        );
        var persistence = host.Persistence;
        var probe = new TimeJobEntity { Id = Guid.NewGuid(), Function = "owner_probe" };
        await persistence.AddTimeJobsAsync([probe], ct);
        var currentOwner = (await persistence.QueueTimeJobsAsync([probe], ct).ToArrayAsync(ct))
            .Should()
            .ContainSingle()
            .Which.Lease.Holder;
        currentOwner.Should().NotBeNullOrWhiteSpace();

        // Leases and due times sit on the store's clock. due_by_node_clock_only is 5 minutes behind the +10m node clock and
        // 5 minutes ahead of the store clock, so slow seeding can never make it due on the store before the claim runs.
        var storeNow = await fixture.ReadStoreUtcNowAsync(ct);
        var expired = storeNow.AddMinutes(-1);
        var live = storeNow.AddMinutes(5);
        DirectClaimCase[] cases =
        [
            new("idle_unleased", JobStatus.Idle, null, NodeDeathPolicy.Retry, null, true),
            new("overdue", JobStatus.Idle, null, NodeDeathPolicy.Retry, null, true, storeNow.AddMinutes(-1)),
            new(
                "due_within_slack",
                JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                true,
                storeNow.AddMilliseconds(500)
            ),
            new(
                "due_by_node_clock_only",
                JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                false,
                storeNow.AddMinutes(5)
            ),
            new("not_yet_due", JobStatus.Idle, null, NodeDeathPolicy.Retry, null, false, storeNow.AddMinutes(20)),
            new(
                "same_owner_live_due",
                JobStatus.Queued,
                currentOwner,
                NodeDeathPolicy.Skip,
                live,
                true,
                storeNow.AddMinutes(-1)
            ),
            new("queued_unleased", JobStatus.Queued, "old@1", NodeDeathPolicy.Retry, null, true),
            new("expired_retry", JobStatus.Queued, "old@2", NodeDeathPolicy.Retry, expired, true),
            new("same_owner_live", JobStatus.Queued, currentOwner, NodeDeathPolicy.Skip, live, true),
            new("in_progress_foreign", JobStatus.InProgress, "foreign@1", NodeDeathPolicy.Retry, live, false),
            new("foreign_live", JobStatus.Queued, "foreign@2", NodeDeathPolicy.Retry, live, false),
            new("expired_mark_failed", JobStatus.Queued, "old@3", NodeDeathPolicy.MarkFailed, expired, true),
            new("expired_skip", JobStatus.Queued, "old@4", NodeDeathPolicy.Skip, expired, true),
            new("succeeded", JobStatus.Succeeded, "foreign@3", NodeDeathPolicy.Retry, null, false),
        ];

        var candidates = new List<TimeJobEntity>();
        var expectedIds = new HashSet<Guid>();
        var refusedBefore = new Dictionary<Guid, (int Status, RowLeaseSnapshot Lease)>();
        foreach (var testCase in cases)
        {
            var id = Guid.NewGuid();
            await fixture.SeedTimeJobAsync(
                id,
                testCase.Function,
                (int)testCase.Status,
                testCase.OwnerId,
                ct,
                testCase.Policy,
                testCase.LockedUntil,
                testCase.ScheduledAt
            );
            var (_, storedToken) = await fixture.ReadTimeJobClaimTimestampsAsync(id, ct);
            candidates.Add(
                new TimeJobEntity
                {
                    Id = id,
                    Function = testCase.Function,
                    UpdatedAt = storedToken,
                }
            );
            if (testCase.ShouldClaim)
            {
                expectedIds.Add(id);
            }
            else
            {
                var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
                refusedBefore[id] = (status, lease);
            }
        }

        var claims = await persistence.QueueTimeJobsAsync([.. candidates], ct).ToArrayAsync(ct);

        claims.Select(x => x.Id).Should().BeEquivalentTo(expectedIds);
        foreach (var claim in claims)
        {
            claim.Lease.State.Should().Be(RowLeaseState.Active);
            claim.Lease.Holder.Should().Be(currentOwner);
            claim.Status.Should().Be(JobStatus.Queued);
        }

        foreach (var (id, before) in refusedBefore)
        {
            var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
            (status, lease).Should().Be(before);
        }
    }

    // A Queued row whose lease lapsed never started, so the fallback
    // reclaims it whatever its policy (a MarkFailed or Skip row whose admission write failed is otherwise stuck).
    [Fact]
    public virtual async Task expired_fallback_claim_reclaims_an_unstarted_row_under_every_node_death_policy()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("fallback-policy", cancellationToken: ct);
        var expired = FixedInstants.LongPast.AddMinutes(-1);
        var scheduledAt = FixedInstants.LongPast.AddMinutes(-2);
        var policies = Enum.GetValues<NodeDeathPolicy>();
        foreach (var policy in policies)
        {
            var cronId = Guid.NewGuid();
            await fixture.SeedCronJobAsync(cronId, policy.ToString(), "* * * * *", policy, ct);
            await fixture.SeedCronOccurrenceAsync(
                Guid.NewGuid(),
                cronId,
                (int)JobStatus.Queued,
                "old@1",
                policy,
                expired,
                scheduledAt.AddSeconds((int)policy),
                ct
            );
            await fixture.SeedTimeJobAsync(
                Guid.NewGuid(),
                policy.ToString(),
                (int)JobStatus.Queued,
                "old@1",
                ct,
                policy,
                expired,
                scheduledAt.AddSeconds((int)policy)
            );
        }

        var occurrences = await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        var timeJobs = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        occurrences
            .Select(x => x.OnNodeDeath)
            .Should()
            .BeEquivalentTo(policies, "the claim sweep reclaims every unstarted occurrence");
        timeJobs
            .Select(x => x.OnNodeDeath)
            .Should()
            .BeEquivalentTo(policies, "the claim sweep reclaims every unstarted time job");
    }

    // An occurrence reclaimed to Idle after its definition was paused, and a lapsed Queued lease of one, are both
    // fallback candidates by status; a paused definition's occurrences stay where they are until it resumes.
    [Fact]
    public virtual async Task fallback_cron_sweep_leaves_occurrences_of_a_paused_definition_untouched()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("fallback-paused", cancellationToken: ct);
        var scheduledAt = FixedInstants.LongPast;
        var (pausedId, activeId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(pausedId, "paused", "* * * * *", NodeDeathPolicy.Retry, ct, isPaused: true);
        await fixture.SeedCronJobAsync(activeId, "active", "* * * * *", NodeDeathPolicy.Retry, ct);
        var (pausedIdle, pausedLapsed, activeIdle) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronOccurrenceAsync(
            pausedIdle,
            pausedId,
            (int)JobStatus.Idle,
            null,
            NodeDeathPolicy.Retry,
            null,
            scheduledAt,
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            pausedLapsed,
            pausedId,
            (int)JobStatus.Queued,
            "old@1",
            NodeDeathPolicy.Retry,
            FixedInstants.LongPast.AddMinutes(-1),
            scheduledAt.AddSeconds(1),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            activeIdle,
            activeId,
            (int)JobStatus.Idle,
            null,
            NodeDeathPolicy.Retry,
            null,
            scheduledAt,
            ct
        );

        var occurrences = await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);

        occurrences
            .Select(x => x.Id)
            .Should()
            .Equal([activeIdle], "the claim sweep skips a paused definition's occurrences");
        (await fixture.ReadCronOccurrenceAsync(pausedIdle, ct))
            .Should()
            .Be(((int)JobStatus.Idle, (string?)null), "the claim sweep leaves the Idle row alone");
        (await fixture.ReadCronOccurrenceAsync(pausedLapsed, ct))
            .Should()
            .Be(((int)JobStatus.Queued, "old@1"), "the claim sweep leaves the lapsed row alone");
    }

    [Fact]
    public virtual async Task many_synchronized_workers_claim_each_fallback_cron_occurrence_once()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("fallback-contention-a", ct);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "fallback-contention", "* * * * *", NodeDeathPolicy.Retry, ct);
        await _SeedIdleCronOccurrencesAsync(cronId, 100, FixedInstants.LongPast, ct);

        var persistence = host.Persistence;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable
            .Range(0, 100)
            .Select(_ =>
                _AfterGateAsync(gate.Task, () => persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct))
            );
        var claimsTask = Task.WhenAll(workers);

        gate.SetResult();
        var claims = (await claimsTask).SelectMany(x => x).ToArray();

        claims.Should().OnlyHaveUniqueItems(x => x.Id);
        claims.Should().HaveCount(100);
    }

    [Fact]
    public virtual async Task claim_sweep_claims_at_most_one_batch_per_sweep()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sweep-bounded-a", ct);
        var persistence = host.Persistence;
        var scheduledAt = FixedInstants.LongPast;
        var roots = Enumerable
            .Range(0, 101)
            .Select(index => JobsClaimTrees.Create(scheduledAt.AddMilliseconds(index)))
            .ToArray();
        await persistence.AddTimeJobsAsync(roots, ct);

        var firstSweep = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        var secondSweep = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        var thirdSweep = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        firstSweep.Should().HaveCount(100); // The claim batch ceiling.
#pragma warning disable FAA0001 // This already uses ordered Equal; the analyzer misidentifies the projected identifier assertion.
        firstSweep.Select(x => x.Id).Should().Equal(roots.Take(100).Select(x => x.Id));
#pragma warning restore FAA0001
        secondSweep.Should().ContainSingle().Which.Id.Should().Be(roots[^1].Id);
        thirdSweep.Should().BeEmpty();
        await fixture.AssertDescendantsShareLeaseAsync(roots[0], ct);

        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "bounded-cron", "* * * * *", NodeDeathPolicy.Retry, ct);
        var occurrenceIds = await _SeedIdleCronOccurrencesAsync(cronId, 101, scheduledAt, ct);

        var firstCronSweep = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        var secondCronSweep = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        var thirdCronSweep = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);

        firstCronSweep.Should().HaveCount(100);
        firstCronSweep.Select(x => x.Id).Should().Equal(occurrenceIds.Take(100));
        secondCronSweep.Should().ContainSingle().Which.Id.Should().Be(occurrenceIds[^1]);
        thirdCronSweep.Should().BeEmpty();
    }

    [Fact]
    public virtual async Task concurrent_missing_cron_occurrence_creation_is_deduplicated()
    {
        var ct = AbortToken;
        await using var firstHost = await fixture.StartHostAsync("create-a", ct);
        await using var secondHost = await fixture.StartPeerHostAsync("create-b", ct);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "create", "* * * * *", NodeDeathPolicy.Retry, ct);
        var scheduledAt = FixedInstants.FarFuture;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<CronJobOccurrenceEntity[]> createAsync(IJobPersistenceProvider persistence) =>
            _AfterGateAsync(gate.Task, () =>
                persistence
                    .QueueCronJobOccurrencesAsync(
                        (
                            scheduledAt,
                            [
                                new JobManagerDispatchContext(cronId)
                                {
                                    FunctionName = "create",
                                    Expression = "* * * * *",
                                },
                            ]
                        ),
                        ct
                    )
                    .ToArrayAsync(ct)
            );

        var firstClaim = createAsync(firstHost.Persistence);
        var secondClaim = createAsync(secondHost.Persistence);
        gate.SetResult();
        var claims = await Task.WhenAll(firstClaim, secondClaim);

        claims.SelectMany(x => x).Should().ContainSingle();
        (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(1);
    }

    [Fact]
    public virtual async Task deleting_a_chain_root_removes_the_whole_descendant_tree()
    {
        // The self-referential parent FK is DeleteBehavior.NoAction, so deletion must remove the whole subtree,
        // deepest level first.
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-delete", ct);
        var root = JobsClaimTrees.Create(FixedInstants.FarFuture);
        await host.Persistence.AddTimeJobsAsync([root], ct);
        var totalNodes = await fixture.CountTimeJobsAsync(ct);
        totalNodes.Should().BeGreaterThan(1, "the seeded tree must actually have descendants");

        var removed = await host.Persistence.RemoveTimeJobsAsync([root.Id], ct);

        removed.Should().Be(totalNodes, "every node of the tree is deleted, not just the root");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    [Fact]
    public virtual async Task concurrent_claims_of_one_row_have_exactly_one_winner()
    {
        // Under READ COMMITTED, two claimants racing the SAME row
        // must still resolve to exactly one winner. Round-loops because the interleaving is probabilistic.
        var ct = AbortToken;
        await using var firstHost = await fixture.StartHostAsync("claim-race-a", cancellationToken: ct);
        await using var secondHost = await fixture.StartPeerHostAsync("claim-race-b", cancellationToken: ct);
        var (first, second) = (firstHost.Persistence, secondHost.Persistence);

        for (var round = 0; round < 30; round++)
        {
            var job = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "claim-race",
                ScheduledAt = await fixture.ReadStoreUtcNowAsync(ct),
            };
            await first.AddTimeJobsAsync([job], ct);
            var stored = await first.GetTimeJobByIdAsync(job.Id, ct);
            // Deliberately ONE shared instance here, unlike the disjoint-roots scenario above: the winner's
            // in-place write pre-refreshes the loser's concurrency stamp, so only the acquire predicate's foreign-live-
            // lease arm can reject it. Do not "fix".
            var peeked = new TimeJobEntity { Id = job.Id, UpdatedAt = stored!.UpdatedAt };

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<TimeJobEntity[]> claimAsync(IJobPersistenceProvider p)
            {
                await gate.Task.Bounded();
                return await p.QueueTimeJobsAsync([peeked], ct).ToArrayAsync(ct);
            }

            var firstClaim = claimAsync(first);
            var secondClaim = claimAsync(second);
            gate.SetResult();
            var claims = await Task.WhenAll(firstClaim, secondClaim);

            claims
                .SelectMany(x => x)
                .Count(x => x.Id == job.Id)
                .Should()
                .Be(
                    1,
                    "round {0}: exactly one claimant may win a single-row claim race — two winners means the "
                        + "optimistic gate is not re-evaluated against the committed row",
                    round
                );
        }
    }

    /// <summary>
    /// Two nodes race to claim the same row: the node that loses records exactly one claim conflict, tagged with its
    /// claim strategy, and the winner records none. Repeated because which node wins, and whether the loser waits on
    /// the winner's lock or finds the row already taken, varies from round to round.
    /// </summary>
    public virtual async Task racing_claims_of_one_row_record_one_conflict_on_the_loser(string strategy)
    {
        var ct = AbortToken;
        await using var firstHost = await fixture.StartHostAsync("conflict-race-a", cancellationToken: ct);
        await using var secondHost = await fixture.StartPeerHostAsync("conflict-race-b", cancellationToken: ct);
        using var conflicts = new ClaimConflictRecorder();
        var (first, second) = (firstHost.Persistence, secondHost.Persistence);

        for (var round = 0; round < 5; round++)
        {
            conflicts.Clear();
            var job = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "conflict-race",
                ScheduledAt = await fixture.ReadStoreUtcNowAsync(ct),
            };
            await first.AddTimeJobsAsync([job], ct);

            // Each node claims from its own peek of the row, as two schedulers polling the same store do.
            var firstPeek = (await first.GetTimeJobByIdAsync(job.Id, ct))!;
            var secondPeek = (await second.GetTimeJobByIdAsync(job.Id, ct))!;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<int> claimAsync(string node, IJobPersistenceProvider persistence, TimeJobEntity peek)
            {
                conflicts.Claimant.Value = node;
                await gate.Task.Bounded();
                return (await persistence.QueueTimeJobsAsync([peek], ct).ToArrayAsync(ct)).Length;
            }

            var firstClaim = claimAsync("a", first, firstPeek);
            var secondClaim = claimAsync("b", second, secondPeek);
            gate.SetResult();
            var claimed = await Task.WhenAll(firstClaim, secondClaim);

            claimed.Sum().Should().Be(1, "round {0}: exactly one node wins the row", round);
            var loser = claimed[0] == 0 ? "a" : "b";
            var recorded = conflicts.Recorded.Should().ContainSingle("round {0}: only the loser lost a row", round);
            recorded.Subject.Claimant.Should().Be(loser);
            recorded.Subject.Value.Should().Be(1);
            recorded.Subject.Strategy.Should().Be(strategy);
        }
    }

    /// <summary>
    /// The migration-replacement contract, and the pair of producers that makes it need a typed column. Both write
    /// <c>Skipped</c> with the identical <c>SkippedReason</c> "Cron definition updated" and owe OPPOSITE answers: the
    /// startup seeding migration retires the row without creating a replacement, so its fire is still owed, while a
    /// runtime schedule edit creates its own replacement and would double-run if the old instant re-fired.
    /// </summary>
    [Fact]
    public virtual async Task a_migration_retired_occurrence_re_fires_while_an_edit_replaced_one_does_not()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("terminal-dedup", cancellationToken: ct);
        var persistence = host.Persistence;

        // Whole seconds: PostgreSQL stores DateTimeOffset at microsecond granularity.
        var now = await fixture.ReadStoreUtcNowAsync(ct);
        var baseInstant = new DateTimeOffset(
            now.Year,
            now.Month,
            now.Day,
            now.Hour,
            now.Minute,
            now.Second,
            TimeSpan.Zero
        );
        var targetInstant = baseInstant.AddMinutes(1);

        // Two definitions rather than two instants on one, so neither verdict can be an artefact of the other.
        var (owedCronId, replacedCronId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(owedCronId, "terminal-dedup", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronJobAsync(replacedCronId, "terminal-dedup", "* * * * *", NodeDeathPolicy.Retry, ct);

        var (owedSkippedId, replacedSkippedId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronOccurrenceAsync(
            owedSkippedId,
            owedCronId,
            (int)JobStatus.Skipped,
            null,
            NodeDeathPolicy.Retry,
            null,
            targetInstant,
            ct,
            "Cron definition updated",
            CronOccurrenceDisposition.ReplacementOwed
        );
        await fixture.SeedCronOccurrenceAsync(
            replacedSkippedId,
            replacedCronId,
            (int)JobStatus.Skipped,
            null,
            NodeDeathPolicy.Retry,
            null,
            targetInstant,
            ct,
            "Cron definition updated",
            CronOccurrenceDisposition.Superseded
        );

        // NextCronOccurrence is null (the earliest-available read skips terminal rows), so dispatch takes the insert path.
        var owedClaim = await persistence
            .QueueCronJobOccurrencesAsync((targetInstant, [_DedupContext(owedCronId)]), ct)
            .ToArrayAsync(ct);
        var replacedClaim = await persistence
            .QueueCronJobOccurrencesAsync((targetInstant, [_DedupContext(replacedCronId)]), ct)
            .ToArrayAsync(ct);

        var occurrence = owedClaim
            .Should()
            .ContainSingle("the seeding migration left this instant unaccounted for")
            .Subject;
        occurrence.Id.Should().NotBe(owedSkippedId);
        occurrence.Status.Should().Be(JobStatus.Queued);
        occurrence.ScheduledAt.Should().BeCloseTo(targetInstant, TimeSpan.FromMicroseconds(1));

        replacedClaim
            .Should()
            .BeEmpty(
                "the runtime edit already issued this instant's replacement — re-firing would double-run the edit"
            );

        (await fixture.CountCronOccurrencesAsync(ct))
            .Should()
            .Be(3, "exactly one of the two retired instants owed a fire");
        (await fixture.ReadCronOccurrenceAsync(owedSkippedId, ct)).Status.Should().Be((int)JobStatus.Skipped);
        (await fixture.ReadCronOccurrenceAsync(replacedSkippedId, ct)).Status.Should().Be((int)JobStatus.Skipped);
    }

    private static JobManagerDispatchContext _DedupContext(Guid cronJobId) =>
        new(cronJobId)
        {
            FunctionName = "terminal-dedup",
            Expression = "* * * * *",
            OnNodeDeath = NodeDeathPolicy.Retry,
        };

    [Fact]
    public virtual async Task long_cron_claim_transaction_publishes_a_fresh_lease()
    {
        var ct = AbortToken;
        var leaseDuration = TimeSpan.FromSeconds(2);
        var transactionStartedAt = new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);
        var committedAt = transactionStartedAt.Add(leaseDuration).AddMilliseconds(500);
        await using var host = await fixture.StartHostAsync(
            "long-claim-a",
            timeProvider: new TransactionElapsedTimeProvider(transactionStartedAt, committedAt),
            leaseDuration: leaseDuration,
            cancellationToken: ct
        );
        var cronId = Guid.NewGuid();
        var scheduledAt = transactionStartedAt.AddMinutes(1);
        await fixture.SeedCronJobAsync(cronId, "long-claim", "* * * * *", NodeDeathPolicy.Retry, ct);
        var context = new JobManagerDispatchContext(cronId)
        {
            FunctionName = "long-claim",
            Expression = "* * * * *",
            OnNodeDeath = NodeDeathPolicy.Retry,
        };

        var claimed = await host
            .Persistence.QueueCronJobOccurrencesAsync((scheduledAt, [context]), ct)
            .ToArrayAsync(ct);

        claimed.Should().ContainSingle();
        claimed[0].Lease.ExpiresAt.Should().BeAfter(committedAt);
        claimed[0].Lease.ExpiresAt.Should().Be(claimed[0].UpdatedAt.Add(leaseDuration));
        (await fixture.ReadCronOccurrenceClaimAsync(claimed[0].Id, ct))
            .ExpiresAt.Should()
            .Be(claimed[0].Lease.ExpiresAt);
    }

    /// <summary>
    /// A full candidate page (the claim strategy's 1,000-job ceiling) is bound as one list of (id, UpdatedAt) rows, not
    /// two parameters per job, so it stays far from SQL Server's 2,100-parameter limit. Each claim takes one batch;
    /// repeating it over the still-idle rows claims every job exactly once.
    /// </summary>
    [Fact]
    public virtual async Task direct_claim_of_a_full_candidate_page_claims_every_job_once()
    {
        var ct = AbortToken;
        // Seeding and claiming a full page runs on the steady membership profile so a stalled heartbeat never reclaims.
        await using var host = await fixture.StartHostAsync("page-a", ct);
        var persistence = host.Persistence;
        var jobs = Enumerable
            .Range(0, _CandidatePageSize)
            .Select(i => new TimeJobEntity { Id = Guid.NewGuid(), Function = $"page-{i}" })
            .ToArray();
        await persistence.AddTimeJobsAsync(jobs, ct);
        var ids = jobs.Select(x => x.Id).ToHashSet();

        var claimedIds = new List<Guid>();
        var firstClaim = true;
        while (claimedIds.Count < jobs.Length)
        {
            var candidates = await persistence.GetTimeJobsAsync(
                x => ids.Contains(x.Id) && x.Status == JobStatus.Idle,
                ct
            );
            if (firstClaim)
            {
                candidates.Should().HaveCount(_CandidatePageSize);
                firstClaim = false;
            }

            var claimed = await persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct);
            claimed.Should().HaveCount(Math.Min(JobsClaimDefaults.MaxClaimBatchSize, candidates.Length));
            claimedIds.AddRange(claimed.Select(x => x.Id));
        }

        // Sorted, because BeEquivalentTo compares every pair of a list this long.
        claimedIds.Order().Should().Equal(ids.Order());
        var stored = await persistence.GetTimeJobsAsync(x => ids.Contains(x.Id), ct);
        stored.Should().OnlyContain(x => x.Status == JobStatus.Queued && x.Lease.State == RowLeaseState.Active);
    }

    /// <summary>
    /// The peek reads at most one claim candidate page, the same rows the native claim keeps: the first page in the
    /// store's (ScheduledAt, Id) order. The expected order is read back with the store's own ORDER BY because each
    /// engine sorts its uuid type differently from <see cref="Guid" />.
    /// </summary>
    [Fact]
    public virtual async Task peek_returns_at_most_one_candidate_page_in_store_order()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("peek-page-a", ct);
        var now = (await fixture.ReadStoreUtcNowAsync(ct)).AddSeconds(30);
        var second = now.TruncateToSeconds();
        var jobs = Enumerable
            .Range(0, _CandidatePageSize + 1)
            .Select(i => new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "peek-page",
                ScheduledAt = second.AddMilliseconds(i % 4 * 100),
            })
            .ToArray();
        await host.Persistence.AddTimeJobsAsync(jobs, ct);

        var storeOrder = await fixture.QueryRowsAsync(
            $"SELECT \"Id\" FROM {fixture.QualifiedTimeJobsTable} WHERE \"Function\" = 'peek-page' ORDER BY \"ScheduledAt\", \"Id\";",
            static (reader, _) => Task.FromResult(reader.GetGuid(0)),
            ct
        );
        storeOrder.Should().HaveCount(jobs.Length);

        var page = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        page.Select(x => x.Id).Should().Equal(storeOrder.Take(_CandidatePageSize));
    }

    /// <summary>
    /// The direct claim matches each job's id and expected UpdatedAt as one row. Two candidates carrying each other's
    /// stamps must both be refused: every id and every stored stamp appears in the request, which is all two
    /// independent lists (ids, stamps) would check, but never in the same row.
    /// </summary>
    [Fact]
    public virtual async Task direct_claim_does_not_match_a_stamp_from_another_candidate()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("pairs-a", ct);
        var persistence = host.Persistence;
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        // Whole-second stamps, so every engine stores them unchanged and each row carries its own.
        var stampBase = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await persistence.AddTimeJobsAsync(
            [
                .. ids.Select(
                    (id, i) =>
                        new TimeJobEntity
                        {
                            Id = id,
                            Function = "pairs",
                            UpdatedAt = stampBase.AddSeconds(i),
                        }
                ),
            ],
            ct
        );

        var first = (await persistence.GetTimeJobsAsync(x => x.Id == ids[0], ct)).Single();
        var second = (await persistence.GetTimeJobsAsync(x => x.Id == ids[1], ct)).Single();
        var matching = (await persistence.GetTimeJobsAsync(x => x.Id == ids[2], ct)).Single();
        first.UpdatedAt.Should().NotBe(second.UpdatedAt);
        (first.UpdatedAt, second.UpdatedAt) = (second.UpdatedAt, first.UpdatedAt);

        var claimed = await persistence.QueueTimeJobsAsync([first, second, matching], ct).ToArrayAsync(ct);

        claimed.Select(x => x.Id).Should().Equal(matching.Id);
        foreach (var refused in new[] { ids[0], ids[1] })
        {
            (await fixture.ReadTimeJobAsync(refused, ct)).Should().Be(((int)JobStatus.Idle, null));
        }
    }

    private sealed class TransactionElapsedTimeProvider(DateTimeOffset startedAt, DateTimeOffset committedAt)
        : TimeProvider
    {
        private int _reads;

        public override DateTimeOffset GetUtcNow() => Interlocked.Increment(ref _reads) == 1 ? startedAt : committedAt;
    }

    private sealed record DirectClaimCase(
        string Function,
        JobStatus Status,
        string? OwnerId,
        NodeDeathPolicy Policy,
        DateTimeOffset? LockedUntil,
        bool ShouldClaim,
        DateTimeOffset? ScheduledAt = null
    );

    private async Task<Guid[]> _SeedIdleCronOccurrencesAsync(
        Guid cronId,
        int count,
        DateTimeOffset scheduledAt,
        CancellationToken ct
    )
    {
        var ids = new Guid[count];
        var occurrences = new (Guid Id, DateTimeOffset ScheduledAt)[count];
        for (var index = 0; index < count; index++)
        {
            ids[index] = Guid.NewGuid();
            occurrences[index] = (ids[index], scheduledAt.AddMilliseconds(index));
        }

        await fixture.SeedIdleCronOccurrencesAsync(cronId, NodeDeathPolicy.Retry, occurrences, ct);
        return ids;
    }

    private static async Task<T> _AfterGateAsync<T>(Task gate, Func<ValueTask<T>> action)
    {
        await gate;
        return await action();
    }

    /// <summary>
    /// Records the Jobs claim-conflict counter, attributed to the claimant whose call flow emitted it. The attribution
    /// rides an async-local each recorder owns, so a measurement from another test running in parallel in this process
    /// reaches the callback with no claimant and is ignored.
    /// </summary>
    private sealed class ClaimConflictRecorder : IDisposable
    {
        private readonly System.Diagnostics.Metrics.MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Claimant, long Value, string? Strategy)> _recorded = new();

        public AsyncLocal<string?> Claimant { get; } = new();

        public ClaimConflictRecorder()
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (
                    string.Equals(instrument.Meter.Name, "Headless.Jobs", StringComparison.Ordinal)
                    && string.Equals(instrument.Name, "headless.jobs.claim.conflicts", StringComparison.Ordinal)
                )
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>(
                (_, value, tags, _) =>
                {
                    if (Claimant.Value is not { } claimant)
                    {
                        return;
                    }

                    string? strategy = null;
                    foreach (var tag in tags)
                    {
                        if (string.Equals(tag.Key, "headless.jobs.claim.strategy", StringComparison.Ordinal))
                        {
                            strategy = tag.Value as string;
                        }
                    }

                    _recorded.Enqueue((claimant, value, strategy));
                }
            );
            _listener.Start();
        }

        public IReadOnlyCollection<(string Claimant, long Value, string? Strategy)> Recorded => [.. _recorded];

        public void Clear() => _recorded.Clear();

        public void Dispose() => _listener.Dispose();
    }
}

/// <summary>
/// The claim behavior only a server database can show: the statements its driver publishes, and claims that finish
/// while another transaction holds row locks, which a backend with one writer cannot set up.
/// </summary>
public abstract class JobsServerClaimConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.ResetDatabaseAsync(AbortToken);
    }

    /// <summary>
    /// The per-definition daily counts aggregate in storage and count only that definition, over the same inclusive
    /// UTC day window as the all-definitions overload.
    /// </summary>
    [Fact]
    public virtual async Task cron_daily_status_counts_aggregate_in_storage_with_and_without_a_definition_filter()
    {
        var ct = AbortToken;
        var capture = new JobsCommandRecorder();
        await using var host = await fixture.StartInterceptedHostAsync(
            "dashboard-daily-counts",
            capture,
            TimeSpan.FromMinutes(5),
            cancellationToken: ct
        );
        var (cronA, cronB) = (Guid.NewGuid(), Guid.NewGuid());
        var today = FixedInstants.LongPast;
        var firstDay = today.UtcDateTime;
        await fixture.SeedCronJobAsync(cronA, "daily-a", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronJobAsync(cronB, "daily-b", "* * * * *", NodeDeathPolicy.Retry, ct);
        (Guid CronId, JobStatus Status, DateTimeOffset At)[] seeded =
        [
            (cronA, JobStatus.Succeeded, today.AddHours(1)),
            (cronA, JobStatus.Succeeded, today.AddHours(2)),
            (cronA, JobStatus.Failed, today.AddDays(1).AddHours(23)),
            // Past the inclusive end day, so neither overload counts it.
            (cronA, JobStatus.Failed, today.AddDays(2)),
            (cronB, JobStatus.Failed, today.AddHours(3)),
        ];
        foreach (var (cronId, status, at) in seeded)
        {
            await fixture.SeedCronOccurrenceAsync(
                Guid.NewGuid(),
                cronId,
                (int)status,
                null,
                NodeDeathPolicy.Retry,
                null,
                at,
                ct
            );
        }

        capture.Clear();
        var forDefinition = await host.Persistence.GetCronOccurrenceDailyStatusCountsAsync(
            cronA,
            firstDay,
            firstDay.AddDays(1),
            ct
        );
        var forAll = await host.Persistence.GetCronOccurrenceDailyStatusCountsAsync(firstDay, firstDay.AddDays(1), ct);

        // The running host may materialize unleased occurrences of these definitions; it never settles them, so
        // only the seeded terminal statuses are compared.
        static bool seededStatus((DateTime Date, JobStatus Status, int Count) row) =>
            row.Status is JobStatus.Succeeded or JobStatus.Failed;

        forDefinition
            .Where(seededStatus)
            .Should()
            .BeEquivalentTo([(firstDay, JobStatus.Succeeded, 2), (firstDay.AddDays(1), JobStatus.Failed, 1)]);
        forAll
            .Where(seededStatus)
            .Should()
            .BeEquivalentTo([
                (firstDay, JobStatus.Succeeded, 2),
                (firstDay, JobStatus.Failed, 1),
                (firstDay.AddDays(1), JobStatus.Failed, 1),
            ]);

        // Scope the assertion to the CronJobOccurrences aggregates.
        var statements = capture
            .Statements.Where(sql =>
                sql.Contains(fixture.JobsTable("CronJobOccurrences"), StringComparison.Ordinal)
                && sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase)
            )
            .ToArray();
        statements.Should().NotBeEmpty();
        statements.Should().NotContain(sql => sql.Contains(" JOIN ", StringComparison.OrdinalIgnoreCase));
        statements.Should().NotContain(sql => sql.Contains("request", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public virtual async Task cron_graph_projection_uses_distinct_dates_and_storage_side_status_aggregation()
    {
        var ct = AbortToken;
        var capture = new JobsCommandRecorder();
        await using var host = await fixture.StartInterceptedHostAsync(
            "dashboard-projection-a",
            capture,
            TimeSpan.FromMinutes(5),
            cancellationToken: ct
        );
        var cronId = Guid.NewGuid();
        var today = FixedInstants.LongPast;
        await fixture.SeedCronJobAsync(cronId, "dashboard", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            Guid.NewGuid(),
            cronId,
            (int)JobStatus.Succeeded,
            null,
            NodeDeathPolicy.Retry,
            null,
            today.AddDays(-20),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            Guid.NewGuid(),
            cronId,
            (int)JobStatus.Succeeded,
            null,
            NodeDeathPolicy.Retry,
            null,
            today.AddHours(1),
            ct
        );
        await fixture.SeedCronOccurrenceAsync(
            Guid.NewGuid(),
            cronId,
            (int)JobStatus.Failed,
            null,
            NodeDeathPolicy.Retry,
            null,
            today,
            ct
        );
        capture.Clear();

        var projection = await host.Persistence.GetCronOccurrenceGraphStatusCountsAsync(cronId, today.UtcDateTime, ct);

        projection.Where(x => !x.IsRangeBoundary).Sum(x => x.Count).Should().Be(3);
        // The host's background services may issue unrelated Jobs maintenance queries after Clear(); scope the
        // assertion to the dashboard projection's CronJobOccurrences commands.
        var statements = capture
            .Statements.Where(sql =>
                SqlStatementKind.Is(sql, "SELECT")
                && sql.Contains(fixture.JobsTable("CronJobOccurrences"), StringComparison.Ordinal)
            )
            .ToArray();
        statements.Should().HaveCount(2);
        statements.Should().Contain(sql => sql.Contains("DISTINCT", StringComparison.OrdinalIgnoreCase));
        statements.Should().Contain(sql => sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase));
        statements.Should().Contain(sql => sql.Contains("COUNT", StringComparison.OrdinalIgnoreCase));
        statements.Should().NotContain(sql => sql.Contains(" JOIN ", StringComparison.OrdinalIgnoreCase));
        statements.Should().NotContain(sql => sql.Contains("request", StringComparison.OrdinalIgnoreCase));
        statements.Should().NotContain(sql => sql.Contains("exception", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Leasing one job tree touches only that tree's rows. Two nodes that claim different trees at once each hold locks
    /// on the rows they changed until they commit; a claim that reads another tree's rows on the way waits for the other
    /// node, and when both do, the database ends one of them as a deadlock victim.
    /// </summary>
    /// <remarks>
    /// The claims that load the tree afterwards are held to their commit only: that load holds no lock, so it may wait
    /// for another node's rows without ever closing a cycle.
    /// </remarks>
    [Fact]
    public virtual async Task direct_claim_finishes_while_another_transaction_holds_every_other_tree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("claim-own-rows", ct);
        var tree = await _SeedTreeAmongOthersAsync(host, ct);
        var candidates = await host.Persistence.GetTimeJobsAsync(x => x.Id == tree.Id, ct);

        var claimed = await _WhileOtherTreesAreHeldAsync(
            tree,
            () => host.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct).AsTask(),
            committedLease: null,
            ct
        );

        claimed.Should().ContainSingle().Which.Id.Should().Be(tree.Id);
        await fixture.AssertDescendantsShareLeaseAsync(tree, ct);
    }

    /// <inheritdoc cref="direct_claim_finishes_while_another_transaction_holds_every_other_tree"/>
    [Fact]
    public virtual async Task fallback_claim_commits_while_another_transaction_holds_every_other_tree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sweep-own-rows", ct);
        var tree = await _SeedTreeAmongOthersAsync(host, ct);

        var claimed = await _WhileOtherTreesAreHeldAsync(
            tree,
            () => host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct).AsTask(),
            committedLease: tree.Id,
            ct
        );

        claimed.Should().ContainSingle().Which.Id.Should().Be(tree.Id);
        await fixture.AssertDescendantsShareLeaseAsync(tree, ct);
    }

    /// <inheritdoc cref="direct_claim_finishes_while_another_transaction_holds_every_other_tree"/>
    [Fact]
    public virtual async Task timed_child_claim_commits_while_another_transaction_holds_every_other_tree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sweep-own-parent", ct);
        // The claim of a timed child reads its parent's status, so the lookup of the parent has to stay in the tree too.
        var tree = await _SeedTreeAmongOthersAsync(host, ct, childIsDue: true);
        var child = tree.Children.Single();
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Succeeded' WHERE \"Id\" = @id;",
            ct,
            [("@id", tree.Id)]
        );

        var claimed = await _WhileOtherTreesAreHeldAsync(
            tree,
            () => host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct).AsTask(),
            committedLease: child.Id,
            ct
        );

        claimed.Should().ContainSingle().Which.Id.Should().Be(child.Id);
        await fixture.AssertDescendantsShareLeaseAsync(child, ct);
    }

    /// <inheritdoc cref="direct_claim_finishes_while_another_transaction_holds_every_other_tree"/>
    [Fact]
    public virtual async Task immediate_acquire_commits_while_another_transaction_holds_every_other_tree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("acquire-own-rows", ct);
        var tree = await _SeedTreeAmongOthersAsync(host, ct);

        var acquired = await _WhileOtherTreesAreHeldAsync(
            tree,
            () => host.Persistence.AcquireImmediateTimeJobsAsync([tree.Id], ct),
            committedLease: tree.Id,
            ct
        );

        acquired.Should().ContainSingle().Which.Id.Should().Be(tree.Id);
        await fixture.AssertDescendantsShareLeaseAsync(tree, ct);
    }

    /// <inheritdoc cref="direct_claim_finishes_while_another_transaction_holds_every_other_tree"/>
    /// <remarks>
    /// The walk runs under the root's granted lease, so a read that waits for another tree's rows spends that lease. The
    /// immediate acquire cannot show it: it is held only until the root's grant commits, before the walk starts.
    /// </remarks>
    [Fact]
    public virtual async Task descendant_lease_walk_finishes_while_another_transaction_holds_every_other_tree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("walk-own-rows", ct);
        var tree = await _SeedTreeAmongOthersAsync(host, ct);
        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([tree.Id], ct);
        var lease = acquired.Should().ContainSingle().Which.Lease;
        var storage = host.Services.GetRequiredService<RelationalJobsStorage>();
        await using var connection = storage.CreateConnection();
        await connection.OpenAsync(ct);
        var session = new JobsSession(connection, null, storage.Tables, storage.CommandTimeoutSeconds);

        var claimed = await _WhileOtherTreesAreHeldAsync(
            tree,
            () =>
                JobsSubtreeLeaseWalk.LeaseNonTimedDescendantsAsync(
                    session,
                    [new JobsGrantedRow(tree.Id, lease.Generation, lease.ExpiresAt!.Value, lease.TakeoverCount)],
                    lease.Holder!,
                    TimeSpan.FromMinutes(5),
                    SchedulerOptionsBuilder.DefaultMaxChainDepth,
                    cancellationToken: ct
                ),
            committedLease: null,
            ct
        );

        var child = tree.Children.Single();
        claimed[tree.Id].Keys.Should().BeEquivalentTo([tree.Id, child.Id, child.Children.Single().Id]);
        await fixture.AssertDescendantsShareLeaseAsync(tree, ct);
    }

    /// <inheritdoc cref="direct_claim_finishes_while_another_transaction_holds_every_other_tree"/>
    [Fact]
    public virtual async Task lease_renewal_finishes_while_another_transaction_holds_every_other_tree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("renew-own-rows", ct);
        var tree = await _SeedTreeAmongOthersAsync(host, ct);
        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([tree.Id], ct);
        var lease = acquired.Should().ContainSingle().Which.Lease;

        var renewal = await _WhileOtherTreesAreHeldAsync(
            tree,
            () =>
                host.Persistence.RenewTimeJobLeaseAsync(
                    JobsLeaseTables.TimeJob(tree.Id, lease.Generation),
                    lease.Holder!,
                    slideDescendants: true,
                    ct
                ),
            committedLease: null,
            ct
        );

        renewal.Should().Be(JobLeaseRenewalResult.Active);
        await fixture.AssertDescendantsShareLeaseAsync(tree, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task locked_candidate_is_skipped_while_an_unlocked_one_is_claimed(bool cron)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("skip-locked", ct);
        var lockedId = Guid.NewGuid();
        var availableId = Guid.NewGuid();
        await _SeedDuePairAsync(host, cron, lockedId, availableId, ct);
        var table = cron ? fixture.QualifiedCronJobOccurrencesTable : fixture.QualifiedTimeJobsTable;

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = fixture.Sql(
                $"UPDATE {table} SET \"RetryCount\" = \"RetryCount\" + 1 WHERE \"Id\" = @id;"
            );
            JobsCoordinationFixtureExtensions.AddParameter(command, "@id", lockedId);
            (await command.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }

        var claimed = cron
            ? (await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct)).Select(x => x.Id)
            : (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct)).Select(x => x.Id);

        claimed.Should().Equal(availableId);
        await transaction.RollbackAsync(ct);
    }

    [Fact]
    public virtual async Task descendant_stamp_failure_rolls_back_the_root_claim()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("descendant-rollback", ct);
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fail-child",
            RunCondition = RunCondition.OnSuccess,
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "rollback-root",
            ScheduledAt = FixedInstants.LongPast,
            Children = [child],
        };
        await host.Persistence.AddTimeJobsAsync([root], ct);
        await fixture.ExecuteSqlAsync(fixture.CreateFailingDescendantClaimSql, ct);

        try
        {
            var claim = async () => await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

            await claim.Should().ThrowAsync<DbException>().WithMessage("*forced descendant failure*");
            foreach (var job in new[] { root, child })
            {
                var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(job.Id, ct);
                status.Should().Be((int)JobStatus.Idle);
                lease.Should().Be(default(RowLeaseSnapshot));
            }
        }
        finally
        {
            await fixture.ExecuteSqlAsync(fixture.DropFailingDescendantClaimSql, ct);
        }
    }

    [Fact]
    public virtual async Task claim_preserves_sub_second_lease_precision()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "lease-precision",
            leaseDuration: TimeSpan.FromMilliseconds(500),
            cancellationToken: ct
        );
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "sub-second-lease",
            ScheduledAt = FixedInstants.LongPast,
        };
        await host.Persistence.AddTimeJobsAsync([job], ct);

        var claimed = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        claimed.Should().ContainSingle().Which.Id.Should().Be(job.Id);
        var (expiresAt, updatedAt) = await fixture.ReadTimeJobClaimTimestampsAsync(job.Id, ct);
        (expiresAt!.Value - updatedAt).Should().BeCloseTo(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public virtual async Task cron_waves_over_the_same_definitions_in_opposite_order_do_not_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("fence-order", ct);
        var definitionIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in definitionIds)
        {
            // A yearly expression and a far next due time keep the host's own scheduler off these definitions.
            await fixture.SeedCronJobAsync(
                id,
                "fence-order",
                "0 0 1 1 *",
                NodeDeathPolicy.Retry,
                ct,
                nextDueOffsetSeconds: 86_400
            );
        }

        // Each round claims the same instant from both ends, so two claims that lock the definitions in the order the
        // caller passed them would deadlock.
        for (var round = 0; round < 20; round++)
        {
            var instant = FixedInstants.LongPast.AddMinutes(round);
            var forward = definitionIds.Select(_Context).ToArray();
            var backward = definitionIds.Reverse().Select(_Context).ToArray();

            var claims = await Task.WhenAll(
                Task.Run(
                    () =>
                        host.Persistence.QueueCronJobOccurrencesAsync((instant, forward), ct).ToArrayAsync(ct).AsTask(),
                    ct
                ),
                Task.Run(
                    () =>
                        host
                            .Persistence.QueueCronJobOccurrencesAsync((instant, backward), ct)
                            .ToArrayAsync(ct)
                            .AsTask(),
                    ct
                )
            );

            claims
                .SelectMany(x => x)
                .Should()
                .HaveCount(definitionIds.Length, "each definition fires once per instant");
        }

        static JobManagerDispatchContext _Context(Guid id) =>
            new(id)
            {
                FunctionName = "fence-order",
                Expression = "0 0 1 1 *",
                OnNodeDeath = NodeDeathPolicy.Retry,
                NextCronOccurrence = null,
            };
    }

    // The first of each pair is due first, so a claim that did not skip it would take it before the other.
    private async Task _SeedDuePairAsync(StartedJobsHost host, bool cron, Guid first, Guid second, CancellationToken ct)
    {
        if (!cron)
        {
            await host.Persistence.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = first,
                        Function = "locked",
                        ScheduledAt = FixedInstants.LongPast,
                    },
                    new TimeJobEntity
                    {
                        Id = second,
                        Function = "available",
                        ScheduledAt = FixedInstants.LongPast.AddMinutes(1),
                    },
                ],
                ct
            );

            return;
        }

        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "skip-locked", "* * * * *", NodeDeathPolicy.Retry, ct);
        foreach (var (id, offset) in new[] { (first, 0), (second, 1) })
        {
            await fixture.SeedCronOccurrenceAsync(
                id,
                cronId,
                (int)JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                FixedInstants.LongPast.AddMinutes(offset),
                ct
            );
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task a_definition_deleted_while_its_occurrence_is_read_leaves_the_others_readable(bool peek)
    {
        var ct = AbortToken;
        var deletedId = Guid.NewGuid();
        var keptId = Guid.NewGuid();
        var doomed = Guid.NewGuid();
        var healthy = Guid.NewGuid();
        var deletion = new DefinitionDeletion();
        await using var host = await fixture.StartHostAsync(
            "definition-delete",
            interceptor: deletion,
            waitForStampOwner: true,
            cancellationToken: ct
        );

        foreach (var (definitionId, occurrenceId, minute) in new[] { (deletedId, doomed, 0), (keptId, healthy, 1) })
        {
            await fixture.SeedCronJobAsync(definitionId, "deleted-or-kept", "* * * * *", NodeDeathPolicy.Retry, ct);
            await fixture.SeedCronOccurrenceAsync(
                occurrenceId,
                definitionId,
                (int)JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                FixedInstants.FarFuture.AddMinutes(minute),
                ct
            );
        }

        deletion.Arm(fixture.JobsTable("CronJobs"), async () =>
        {
            await using var editor = await host
                .Services.GetRequiredService<JobsTestDbFactory>()
                .CreateDbContextAsync(ct);
            await editor.Set<CronJobEntity>().Where(x => x.Id == deletedId).ExecuteDeleteAsync(ct);
        });

        var read = peek
            ? [await host.Persistence.GetEarliestAvailableCronOccurrenceAsync([deletedId, keptId], ct)]
            : await host.Persistence.AcquireImmediateCronOccurrencesAsync([doomed, healthy], ct);

        deletion.Fired.Should().BeTrue();
        read.Should().ContainSingle();
        read[0].Id.Should().Be(healthy);
        read[0].CronJob!.Id.Should().Be(keptId);
    }

    // Deletes a definition just before the store's first read of definition rows.
    private sealed class DefinitionDeletion : JobsCommandInterceptor
    {
        private Func<Task>? _delete;
        private string _table = string.Empty;

        public bool Fired { get; private set; }

        public void Arm(string table, Func<Task> delete)
        {
            _table = table;
            _delete = delete;
        }

        public override void CommandExecuting(DbCommand command)
        {
            if (
                !SqlStatementKind.Is(command.CommandText, "SELECT")
                || !command.CommandText.Contains(_table, StringComparison.Ordinal)
                || !command.CommandText.Contains("expression", StringComparison.OrdinalIgnoreCase)
                || Interlocked.Exchange(ref _delete, null) is not { } delete
            )
            {
                return;
            }

            Hold(delete);
            Fired = true;
        }
    }

    /// <summary>
    /// How many trees another node holds. Few, because in a small table reading every row is the cheapest plan, so a
    /// statement that leaves the choice to the database meets the held rows.
    /// </summary>
    private const int _HeldTrees = 2;

    /// <summary>Stores one overdue tree and <see cref="_HeldTrees"/> later ones.</summary>
    private static async Task<TimeJobEntity> _SeedTreeAmongOthersAsync(
        StartedJobsHost host,
        CancellationToken ct,
        bool childIsDue = false
    )
    {
        // wall-clock: the store compares due times with its own clock, and these lie minutes away from it.
        var now = DateTimeOffset.UtcNow;
        var tree = JobsClaimTrees.Create(now.AddMinutes(-1));
        if (childIsDue)
        {
            tree.Children.Single().ScheduledAt = now.AddMinutes(-1);
        }

        var others = Enumerable.Range(0, _HeldTrees).Select(_ => JobsClaimTrees.Create(now.AddHours(1)));
        await host.Persistence.AddTimeJobsAsync([tree, .. others], ct);

        return tree;
    }

    /// <summary>
    /// Runs <paramref name="action"/> while an open transaction holds changed rows of every tree but
    /// <paramref name="tree"/>. The rows stay held until the action ends or, with <paramref name="committedLease"/>,
    /// until other connections see that row leased.
    /// </summary>
    private async Task<T> _WhileOtherTreesAreHeldAsync<T>(
        TimeJobEntity tree,
        Func<Task<T>> action,
        Guid? committedLease,
        CancellationToken ct
    )
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            // The value has to change: SQL Server lets a reader pass a locked row whose page holds no uncommitted change.
            command.CommandText = fixture.Sql(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"RetryCount\" = \"RetryCount\" + 1 WHERE \"Id\" NOT IN (@root, @child, @grandchild);"
            );
            var child = tree.Children.Single();
            JobsCoordinationFixtureExtensions.AddParameter(command, "@root", tree.Id);
            JobsCoordinationFixtureExtensions.AddParameter(command, "@child", child.Id);
            JobsCoordinationFixtureExtensions.AddParameter(command, "@grandchild", child.Children.Single().Id);
            (await command.ExecuteNonQueryAsync(ct)).Should().Be(3 * _HeldTrees);
        }

        var running = action();
        try
        {
            if (committedLease is { } id)
            {
                await Eventually.UntilAsync(
                    async token =>
                        running.IsFaulted
                        || (await fixture.ReadTimeJobDetailAsync(id, token)).Lease.State == RowLeaseState.Active,
                    cancellationToken: ct
                );
            }
            else
            {
                await running.Bounded();
            }
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }

        return await running;
    }
}

/// <summary>The three-generation job tree the claim facts schedule, and the lease its members must share.</summary>
internal static class JobsClaimTrees
{
    public static TimeJobEntity Create(DateTimeOffset scheduledAt)
    {
        var grandchild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "grandchild",
            RunCondition = RunCondition.OnSuccess,
        };
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "child",
            RunCondition = RunCondition.OnSuccess,
            Children = [grandchild],
        };
        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "root",
            ScheduledAt = scheduledAt,
            Children = [child],
        };
    }

    public static async Task AssertDescendantsShareLeaseAsync(
        this IJobsCoordinationFixture fixture,
        TimeJobEntity root,
        CancellationToken ct
    )
    {
        var rootLease = (await fixture.ReadTimeJobDetailAsync(root.Id, ct)).Lease;
        var rootOwner = JobsCoordinationFixtureExtensions.ActiveHolder(rootLease);
        rootOwner.Should().NotBeNullOrWhiteSpace();
        rootLease.ExpiresAt.Should().NotBeNull();

        foreach (var descendant in root.Children.SelectMany(x => x.Children.Prepend(x)))
        {
            var descendantLease = (await fixture.ReadTimeJobDetailAsync(descendant.Id, ct)).Lease;
            JobsCoordinationFixtureExtensions.ActiveHolder(descendantLease).Should().Be(rootOwner);
            descendantLease.ExpiresAt.Should().Be(rootLease.ExpiresAt);
        }
    }
}
