// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerClaimStrategyTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task locked_candidate_is_skipped_while_an_unlocked_root_is_claimed()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("readpast-a");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var cronId = Guid.NewGuid();
            var lockedId = Guid.NewGuid();
            var availableId = Guid.NewGuid();
            await fixture.SeedCronJobAsync(cronId, "readpast", "* * * * *", NodeDeathPolicy.Retry, ct);
            await fixture.SeedCronOccurrenceAsync(
                lockedId,
                cronId,
                (int)JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                FixedInstants.LongPast,
                ct
            );
            await fixture.SeedCronOccurrenceAsync(
                availableId,
                cronId,
                (int)JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                FixedInstants.LongPast.AddMinutes(1),
                ct
            );

            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText =
                    $"SELECT [Id] FROM {fixture.QualifiedCronJobOccurrencesTable} WITH (UPDLOCK, ROWLOCK) WHERE [Id] = @id;";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@id";
                parameter.Value = lockedId;
                command.Parameters.Add(parameter);
                await command.ExecuteScalarAsync(ct);
            }

            var claimed = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToListAsync(ct);
            claimed.Select(x => x.Id).Should().Contain(availableId).And.NotContain(lockedId);
            await transaction.RollbackAsync(ct);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public async Task claims_execute_when_read_committed_snapshot_is_enabled()
    {
        var ct = AbortToken;
        // Derived from the fixture's own database, so a run killed before the drop below leaves a database the next
        // run's sweep removes.
        var databaseName = fixture.DerivedDatabaseName($"rcsi_{Guid.NewGuid():N}");
        var masterConnectionString = fixture.AdminConnectionString;
        var databaseConnectionString = new SqlConnectionStringBuilder(masterConnectionString)
        {
            InitialCatalog = databaseName,
        }.ConnectionString;

        var databaseCreated = false;
        IHost? host = null;
        try
        {
            await using (var connection = new SqlConnection(masterConnectionString))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = $"CREATE DATABASE [{databaseName}];";
                await command.ExecuteNonQueryAsync(ct);
                databaseCreated = true;
                command.CommandText = $"ALTER DATABASE [{databaseName}] SET READ_COMMITTED_SNAPSHOT ON;";
                await command.ExecuteNonQueryAsync(ct);
            }

            var rcsiFixture = new SqlServerNativeClaimsFixture(databaseConnectionString);
            host = rcsiFixture.BuildHost("rcsi-a");
            await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
            await host.StartAsync(ct);
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var cronId = Guid.NewGuid();
            var lockedId = Guid.NewGuid();
            var availableId = Guid.NewGuid();
            await rcsiFixture.SeedCronJobAsync(cronId, "rcsi", "* * * * *", NodeDeathPolicy.Retry, ct);
            await rcsiFixture.SeedCronOccurrenceAsync(
                lockedId,
                cronId,
                (int)JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                FixedInstants.LongPast,
                ct
            );
            await rcsiFixture.SeedCronOccurrenceAsync(
                availableId,
                cronId,
                (int)JobStatus.Idle,
                null,
                NodeDeathPolicy.Retry,
                null,
                FixedInstants.LongPast.AddMinutes(1),
                ct
            );

            await using var lockConnection = new SqlConnection(databaseConnectionString);
            await lockConnection.OpenAsync(ct);
            await using var lockTransaction = await lockConnection.BeginTransactionAsync(ct);
            await using (var lockCommand = lockConnection.CreateCommand())
            {
                lockCommand.Transaction = (SqlTransaction)lockTransaction;
                lockCommand.CommandText =
                    $"SELECT [Id] FROM {rcsiFixture.QualifiedCronJobOccurrencesTable} WITH (UPDLOCK, ROWLOCK) WHERE [Id] = @id;";
                lockCommand.Parameters.Add(new SqlParameter("id", lockedId));
                await lockCommand.ExecuteScalarAsync(ct);
            }

            var claimed = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);

            claimed.Select(x => x.Id).Should().Contain(availableId).And.NotContain(lockedId);
            await lockTransaction.RollbackAsync(ct);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (host is not null)
            {
                await host.StopAsync(cleanup.Token);
                host.Dispose();
            }

            if (databaseCreated)
            {
                await using var connection = new SqlConnection(masterConnectionString);
                await connection.OpenAsync(cleanup.Token);
                await using var command = connection.CreateCommand();
                command.CommandText =
                    $"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}];";
                await command.ExecuteNonQueryAsync(cleanup.Token);
            }
        }
    }

    /// <summary>
    /// An app can map an entity of its own to the jobs table, and one of its columns can have the name EF Core reads a raw
    /// query's lease under. A peek that selects every column of the table would then select that name twice.
    /// </summary>
    [Fact]
    public async Task peek_reads_a_jobs_table_an_app_entity_shares()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildMappedHost<SqlServerSharedTableJobsDbContext>(
            "shared-table",
            HeadlessStorageDefaults.Schema
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<SqlServerSharedTableJobsDbContext>(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var job = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "shared",
                ScheduledAt = FixedInstants.FarFuture,
            };
            await persistence.AddTimeJobsAsync([job], ct);

            var peek = await persistence.GetEarliestTimeJobsAsync(ct);

            peek.Jobs.Select(x => x.Id).Should().Equal(job.Id);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host.StopAsync(cleanup.Token);
        }
    }

    [Fact]
    public async Task custom_schema_table_and_column_mappings_are_used_by_native_claims_and_peeks()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildMappedHost<SqlServerMappedJobsDbContext>("mapped-sql-a", "mapped_jobs");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<SqlServerMappedJobsDbContext>(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var job = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "mapped",
                ScheduledAt = FixedInstants.LongPast,
            };
            await persistence.AddTimeJobsAsync([job], ct);

            var claimed = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

            claimed.Should().ContainSingle().Which.Id.Should().Be(job.Id);
            claimed[0].Lease.Holder.Should().NotBeNullOrWhiteSpace();

            var cronId = Guid.NewGuid();
            var fallbackOccurrenceId = Guid.NewGuid();
            var factory = host.Services.GetRequiredService<IDbContextFactory<SqlServerMappedJobsDbContext>>();
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                db.Set<CronJobEntity>()
                    .Add(
                        new CronJobEntity
                        {
                            Id = cronId,
                            Function = "mapped-cron",
                            ContractVersion = "mapped-v2",
                            Request = [1, 2],
                            Expression = "* * * * *",
                        }
                    );
                db.Set<CronJobOccurrenceEntity>()
                    .Add(
                        new CronJobOccurrenceEntity
                        {
                            Id = fallbackOccurrenceId,
                            CronJobId = cronId,
                            Function = "previous-mapped-cron",
                            ContractVersion = "mapped-v1",
                            Request = [7, 8],
                            ScheduledAt = FixedInstants.LongPast,
                        }
                    );
                await db.SaveChangesAsync(ct);
            }

            var directContext = new JobManagerDispatchContext(cronId)
            {
                FunctionName = "mapped-cron",
                Expression = "* * * * *",
            };
            var direct = await persistence
                .QueueCronJobOccurrencesAsync((FixedInstants.FarFuture, [directContext]), ct)
                .ToArrayAsync(ct);
            direct.Should().ContainSingle();
            direct[0].Function.Should().Be("mapped-cron");
            direct[0].ContractVersion.Should().Be("mapped-v2");
            direct[0].Request.Should().Equal(1, 2);

            var fallback = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
            fallback.Select(x => x.Id).Should().Contain(fallbackOccurrenceId);
            var stored = fallback.Single(x => x.Id == fallbackOccurrenceId);
            stored.Function.Should().Be("previous-mapped-cron");
            stored.ContractVersion.Should().Be("mapped-v1");
            stored.Request.Should().Equal(7, 8);

            var upcomingJob = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "mapped",
                ScheduledAt = FixedInstants.FarFuture,
            };
            await persistence.AddTimeJobsAsync([upcomingJob], ct);
            var peekedJobs = await persistence.GetEarliestTimeJobsAsync(ct);
            peekedJobs.Jobs.Should().ContainSingle().Which.Id.Should().Be(upcomingJob.Id);

            var upcomingOccurrenceId = Guid.NewGuid();
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                db.Set<CronJobOccurrenceEntity>()
                    .Add(
                        new CronJobOccurrenceEntity
                        {
                            Id = upcomingOccurrenceId,
                            CronJobId = cronId,
                            Function = "mapped-cron",
                            ContractVersion = "mapped-v2",
                            ScheduledAt = FixedInstants.FarFuture.AddHours(1),
                        }
                    );
                await db.SaveChangesAsync(ct);
            }

            var peekedOccurrence = await persistence.GetEarliestAvailableCronOccurrenceAsync([], ct);
            peekedOccurrence.Should().NotBeNull();
            peekedOccurrence.Id.Should().Be(upcomingOccurrenceId);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host.StopAsync(cleanup.Token);
            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(cleanup.Token);
            await using var command = connection.CreateCommand();
            command.CommandText =
                "DROP TABLE IF EXISTS [mapped_jobs].[TimeJobAttempts];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[CronJobOccurrenceAttempts];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[native_cron_occurrences];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[native_time_jobs];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[CronJobs];"
                // The reservation table follows the configured schema like every other Jobs table, so it lands here
                // too and SQL Server refuses to drop a schema that still owns it.
                + "DROP TABLE IF EXISTS [mapped_jobs].[TimeJobIdempotencyReservations];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[WorkflowInstances];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[JobValues];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[JobSignalKeys];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[JobSignalQuotaBuckets];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[JobCompensationDescriptors];"
                + "DROP TABLE IF EXISTS [mapped_jobs].[JobWorkflowEvents];"
                + "IF EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'mapped_jobs') DROP SCHEMA [mapped_jobs];";
            await command.ExecuteNonQueryAsync(cleanup.Token);
        }
    }

    [Fact]
    public async Task native_claim_preserves_sub_second_lease_precision()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        var leaseDuration = TimeSpan.FromMilliseconds(500);
        using var host = fixture.BuildHost("precision-sql-a", leaseDuration: leaseDuration);
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var job = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "sub-second-lease",
                ScheduledAt = FixedInstants.LongPast,
            };
            await persistence.AddTimeJobsAsync([job], ct);

            var claimed = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

            claimed.Should().ContainSingle().Which.Id.Should().Be(job.Id);
            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT [UpdatedAt], [LeaseExpiresAt] FROM {fixture.QualifiedTimeJobsTable} WHERE [Id] = @id;";
            command.Parameters.Add(new SqlParameter("id", job.Id));
            await using var reader = await command.ExecuteReaderAsync(ct);
            (await reader.ReadAsync(ct)).Should().BeTrue();
            var updatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, ct);
            var persistedLeaseDuration = await reader.GetFieldValueAsync<DateTimeOffset>(1, ct) - updatedAt;

            persistedLeaseDuration.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(499));
            persistedLeaseDuration.Should().BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(501));
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public async Task descendant_stamp_failure_rolls_back_the_root_claim()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("rollback-sql-a");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await using (var connection = fixture.CreateConnection())
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"CREATE TRIGGER [headless].[fail_descendant_claim] ON {fixture.QualifiedTimeJobsTable} AFTER UPDATE AS "
                + "IF EXISTS (SELECT 1 FROM inserted WHERE [Function] = 'fail-child' AND [LeaseHolder] IS NOT NULL) "
                + "THROW 51000, 'forced descendant failure', 1;";
            await command.ExecuteNonQueryAsync(ct);
        }

        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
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
            await persistence.AddTimeJobsAsync([root], ct);
            var claim = async () => await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
            await claim.Should().ThrowAsync<SqlException>();

            foreach (var job in new[] { root, child })
            {
                // The claim rolled back, so neither row was ever leased.
                var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(job.Id, ct);
                status.Should().Be((int)JobStatus.Idle);
                lease.Should().Be(default(RowLeaseSnapshot));
            }
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public async Task cas_cron_waves_over_the_same_definitions_in_opposite_order_do_not_deadlock()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("cas-fence-order");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        // Started for the owner identity the claim stamps; the yearly expression and a far next-due keep the host's own
        // scheduler off these definitions.
        await host.StartAsync(ct);

        try
        {
            var strategy = ActivatorUtilities.CreateInstance<EfCoreCasJobsClaimStrategy<JobsDbContext>>(host.Services);
            var definitionIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
            foreach (var id in definitionIds)
            {
                await fixture.SeedCronJobAsync(
                    id,
                    "fence-order",
                    "0 0 1 1 *",
                    NodeDeathPolicy.Retry,
                    ct,
                    nextDueOffsetSeconds: 86_400
                );
            }

            // Each round claims the same instant from both ends: before the fence loop ran in one global order, the
            // two transactions locked the definitions in opposite orders and one became a deadlock victim.
            for (var round = 0; round < 20; round++)
            {
                var instant = FixedInstants.LongPast.AddMinutes(round);
                var forward = definitionIds.Select(_Context).ToArray();
                var backward = definitionIds.Reverse().Select(_Context).ToArray();

                var claims = await Task.WhenAll(
                    Task.Run(
                        () => strategy.ClaimCronJobOccurrencesAsync((instant, forward), ct).ToArrayAsync(ct).AsTask(),
                        ct
                    ),
                    Task.Run(
                        () => strategy.ClaimCronJobOccurrencesAsync((instant, backward), ct).ToArrayAsync(ct).AsTask(),
                        ct
                    )
                );

                claims
                    .SelectMany(x => x)
                    .Should()
                    .HaveCount(definitionIds.Length, "each definition fires once per instant");
                foreach (var (claimed, input) in claims.Zip([forward, backward]))
                {
                    var inputOrder = input.Select(x => x.Id).ToList();
                    claimed
                        .Select(x => inputOrder.IndexOf(x.CronJobId))
                        .Should()
                        .BeInAscendingOrder("results keep the order the caller passed");
                }
            }
        }
        finally
        {
            await host.StopAsync(ct);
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

    [Fact]
    public async Task cancellation_before_commit_rolls_back_mutations()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("cancel-sql-a");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var job = new TimeJobEntity { Id = Guid.NewGuid(), Function = "cancel" };
            await persistence.AddTimeJobsAsync([job], ct);
            var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
            using var cancellation = new CancellationTokenSource();

            await using (
                var claimTransaction = await JobsClaimTransaction<JobsDbContext>.CreateAsync(
                    factory,
                    new SqlAutonomousAttempt(),
                    ct
                )
            )
            {
                await using var command = claimTransaction.DbContext.Database.GetDbConnection().CreateCommand();
                command.Transaction = claimTransaction.Transaction.GetDbTransaction();
                command.CommandText =
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET [LeaseHolder] = 'partial' WHERE [Id] = @id;";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@id";
                parameter.Value = job.Id;
                command.Parameters.Add(parameter);
                await command.ExecuteNonQueryAsync(ct);
                await cancellation.CancelAsync();

                var commit = async () => await claimTransaction.CommitAsync(cancellation.Token);
                await commit.Should().ThrowAsync<OperationCanceledException>();
            }

            (await fixture.ReadTimeJobDetailAsync(job.Id, ct)).Lease.Holder.Should().BeNull();
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public async Task direct_claim_does_not_lock_unrelated_descendants_or_deadlock_with_peers()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("claim-no-desc-lock", ct);
        var persistence = host.Persistence;

        // Two disjoint trees: rootA is due and in candidates; rootB is future and not in candidates, but childB is an
        // untimed Idle descendant (ScheduledAt IS NULL). Without a PK seek on _ClaimRootsAsync, SQL Server walks the
        // filtered claimable index from ScheduledAt IS NULL under UPDLOCK, skipping childA via READPAST and holding
        // a transaction-duration U lock on childB until commit. When a peer holding childA updates childB while
        // _StampDescendantsAsync waits on childA, SQL Server raises error 1205 on every retry attempt.
        var childA = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "desc-lock-child-a",
            RunCondition = RunCondition.OnSuccess,
        };
        var rootA = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "desc-lock-root-a",
            ScheduledAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Children = [childA],
        };
        var childB = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "desc-lock-child-b",
            RunCondition = RunCondition.OnSuccess,
        };
        var rootB = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "desc-lock-root-b",
            ScheduledAt = new DateTimeOffset(2099, 1, 2, 0, 0, 0, TimeSpan.Zero),
            Children = [childB],
        };
        await persistence.AddTimeJobsAsync([rootA, rootB], ct);

        var candidates = (await persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        candidates.Should().ContainSingle().Which.Id.Should().Be(rootA.Id);

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [ScheduledAt] = {fixture.UtcNowOffsetSqlExpression(-10)} WHERE [Id] = @id;",
            ct,
            ("@id", rootA.Id)
        );

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        // LOW priority makes the competitor transaction the deterministic deadlock victim if _ClaimRootsAsync leaked
        // an UPDLOCK onto childB, surfacing error 1205 immediately instead of being masked by claim retries.
        await using (var priority = new SqlCommand("SET DEADLOCK_PRIORITY LOW;", competitor))
        {
            await priority.ExecuteNonQueryAsync(ct);
        }

        await using var tx = (SqlTransaction)
            await competitor.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        int competitorSpid;
        await using (var spidCmd = new SqlCommand("SELECT CAST(@@SPID AS int);", competitor, tx))
        {
            competitorSpid = (int)(await spidCmd.ExecuteScalarAsync(ct))!;
        }

        // Hold an X lock on childA so host's claim pauses inside _StampDescendantsAsync right after _ClaimRootsAsync.
#pragma warning disable CA2100 // Fixture-qualified table name with parameterized id.
        await using (
            var lockChildA = new SqlCommand(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET [RetryCount] = [RetryCount] + 1 WHERE [Id] = @id;",
                competitor,
                tx
            )
        )
#pragma warning restore CA2100
        {
            lockChildA.Parameters.AddWithValue("@id", childA.Id);
            (await lockChildA.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }

        Task<TimeJobEntity[]>? claimTask = null;
        try
        {
            claimTask = persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct).AsTask();

            // Wait until the claim has finished _ClaimRootsAsync and blocked on childA inside _StampDescendantsAsync.
            await Eventually.UntilAsync(
                async probeCt =>
                {
                    await using var monitor = (SqlConnection)fixture.CreateConnection();
                    await monitor.OpenAsync(probeCt);
                    await using var check = new SqlCommand(
                        "SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = @spid AND wait_type LIKE 'LCK_M_%';",
                        monitor
                    );
                    check.Parameters.AddWithValue("@spid", competitorSpid);
                    return Convert.ToInt32(await check.ExecuteScalarAsync(probeCt), CultureInfo.InvariantCulture) > 0;
                },
                blocked => blocked,
                timeout: TimeSpan.FromSeconds(15),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            // If _ClaimRootsAsync leaked an UPDLOCK onto childB, this UPDATE blocks on the claim's transaction and
            // closes a real 1205 deadlock cycle; with the PK seek pinned, childB is unlocked and updates immediately.
#pragma warning disable CA2100 // Fixture-qualified table name with parameterized id.
            await using var touchChildB = new SqlCommand(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET [RetryCount] = [RetryCount] + 1 WHERE [Id] = @id;",
                competitor,
                tx
            );
#pragma warning restore CA2100
            touchChildB.Parameters.AddWithValue("@id", childB.Id);
            (await touchChildB.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }
        finally
        {
            if (tx.Connection is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
        }

        var claimed = await claimTask;
        claimed.Should().ContainSingle().Which.Id.Should().Be(rootA.Id);
        var (_, rootLease, _, _) = await fixture.ReadTimeJobDetailAsync(rootA.Id, ct);
        var (childStatus, childLease, _, _) = await fixture.ReadTimeJobDetailAsync(childA.Id, ct);
        childStatus.Should().Be((int)JobStatus.Idle);
        childLease.Holder.Should().Be(rootLease.Holder);
        childLease.ExpiresAt.Should().Be(rootLease.ExpiresAt);
        childLease.State.Should().Be(RowLeaseState.Active);
    }

    [Fact]
    public async Task direct_claim_leaves_candidates_past_its_batch_unlocked_for_concurrent_claimers()
    {
        var ct = AbortToken;
        await using var hostA = await fixture.StartHostAsync("claim-chunk-a", ct);
        await using var hostB = await fixture.StartPeerHostAsync("claim-chunk-b", ct);

        // 120 due trees (20 past the 100-root MaxClaimBatchSize). Root 0 is made earlier than roots 1..119 so hostA's
        // first 100-root chunk always includes it; holding an X lock on root 0's child pauses hostA inside
        // _StampDescendantsAsync while its transaction still holds every lock from _ClaimRootsAsync.
        var children = new TimeJobEntity[120];
        var roots = new TimeJobEntity[120];
        var firstRootTime = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var otherRootsTime = firstRootTime.AddMilliseconds(100);
        for (var i = 0; i < roots.Length; i++)
        {
            children[i] = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "chunk-child",
                RunCondition = RunCondition.OnSuccess,
            };
            roots[i] = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "chunk-root",
                ScheduledAt = i == 0 ? firstRootTime : otherRootsTime,
                Children = [children[i]],
            };
        }

        await hostA.Persistence.AddTimeJobsAsync(roots, ct);

        var candidates = (await hostA.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        candidates.Should().HaveCount(roots.Length);

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [ScheduledAt] = CASE WHEN [Id] = @firstId THEN {fixture.UtcNowOffsetSqlExpression(-60)} ELSE {fixture.UtcNowOffsetSqlExpression(-10)} END WHERE [ScheduledAt] IS NOT NULL;",
            ct,
            ("@firstId", roots[0].Id)
        );

        await using var holder = (SqlConnection)fixture.CreateConnection();
        await holder.OpenAsync(ct);
        await using var tx = (SqlTransaction)
            await holder.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        int holderSpid;
        await using (var spidCmd = new SqlCommand("SELECT CAST(@@SPID AS int);", holder, tx))
        {
            holderSpid = (int)(await spidCmd.ExecuteScalarAsync(ct))!;
        }

#pragma warning disable CA2100 // Fixture-qualified table name with parameterized id.
        await using (
            var lockFirstChild = new SqlCommand(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET [LeaseHolder] = 'pause@1' WHERE [Id] = @id;",
                holder,
                tx
            )
        )
#pragma warning restore CA2100
        {
            lockFirstChild.Parameters.AddWithValue("@id", children[0].Id);
            (await lockFirstChild.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }

        Task<TimeJobEntity[]>? hostAClaimTask = null;
        TimeJobEntity[] hostBClaimed;
        try
        {
            hostAClaimTask = hostA.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct).AsTask();

            // Wait deterministically until hostA has finished _ClaimRootsAsync and paused on children[0] inside
            // _StampDescendantsAsync while still holding its open transaction.
            await Eventually.UntilAsync(
                async probeCt =>
                {
                    await using var monitor = (SqlConnection)fixture.CreateConnection();
                    await monitor.OpenAsync(probeCt);
                    await using var check = new SqlCommand(
                        "SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = @spid AND wait_type LIKE 'LCK_M_%';",
                        monitor
                    );
                    check.Parameters.AddWithValue("@spid", holderSpid);
                    return Convert.ToInt32(await check.ExecuteScalarAsync(probeCt), CultureInfo.InvariantCulture) > 0;
                },
                blocked => blocked,
                timeout: TimeSpan.FromSeconds(15),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            // While hostA holds its 100-root claim transaction open, hostB must claim the 20 remaining roots
            // immediately instead of skipping them due to leftover UPDLOCKs past hostA's batch.
            hostBClaimed = await hostB.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct);
        }
        finally
        {
            await tx.RollbackAsync(ct);
            if (hostAClaimTask is not null)
            {
                await hostAClaimTask;
            }
        }

        var hostAClaimed = await hostAClaimTask;
        hostAClaimed.Should().HaveCount(100);
        hostBClaimed
            .Should()
            .HaveCount(
                20,
                "a concurrent claimer must claim the candidates past hostA's 100-root batch while hostA's transaction is open"
            );
        hostAClaimed
            .Select(x => x.Id)
            .Concat(hostBClaimed.Select(x => x.Id))
            .Should()
            .BeEquivalentTo(roots.Select(x => x.Id));
    }

    [Fact]
    public async Task sql_server_cron_materialization_and_workflow_locks_acquire_no_range_locks()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sqlserver-no-holdlock",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        var provider = host.Persistence;
        var cronId = Guid.NewGuid();
        var definition = new CronJobEntity
        {
            Id = cronId,
            Function = "range.check.cron",
            ContractVersion = "1",
            Expression = "* * * * *",
        };
        await provider.InsertCronJobsAsync([definition], ct);

        var wfId = Guid.NewGuid();
        var wfRoot = new TimeJobEntity
        {
            Id = wfId,
            Function = "range.check.wf",
            ScheduledAt = FixedInstants.LongPast,
        };
        var wfCompletion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = new DateTimeOffset(2035, 1, 1, 1, 0, 0, TimeSpan.Zero),
        };
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using (var prep = await dbFactory.CreateDbContextAsync(ct))
        {
            prep.Entry(wfRoot).Property(x => x.WorkflowId).CurrentValue = wfId;
            prep.Entry(wfCompletion).Property(x => x.WorkflowId).CurrentValue = wfId;
        }

        await provider.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = "range-check-wf",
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

        var holdlockCommands = new ConcurrentQueue<string>();
        var rangeLocksObserved = new ConcurrentQueue<string>();
        using var probe = new SqlClientHoldlockProbe(fixture.ConnectionString, holdlockCommands, rangeLocksObserved);

        var scheduledAt = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var dispatch = new JobManagerDispatchContext(cronId)
        {
            FunctionName = definition.Function,
            Expression = definition.Expression,
            ScheduleRevision = definition.ScheduleRevision,
            OnNodeDeath = NodeDeathPolicy.Retry,
        };
        var claimed = await provider.QueueCronJobOccurrencesAsync((scheduledAt, [dispatch]), ct).ToArrayAsync(ct);
        claimed.Should().ContainSingle();

        _ = await provider.CancelWorkflowAsync(wfId, null, rejectCrossTenant: false, ct);

        holdlockCommands.Should().BeEmpty("SQL Server cron claim and workflow locks must not use HOLDLOCK range locks");
        rangeLocksObserved
            .Should()
            .BeEmpty("SQL Server lock manager must hold no Range% locks during these transactions");
    }

    private sealed class SqlClientHoldlockProbe
        : IObserver<System.Diagnostics.DiagnosticListener>,
            IObserver<KeyValuePair<string, object?>>,
            IDisposable
    {
        private readonly AsyncLocal<bool> _armed = new();
        private readonly string _connectionString;
        private readonly ConcurrentQueue<string> _holdlockCommands;
        private readonly ConcurrentQueue<string> _rangeLocks;
        private readonly IDisposable _listeners;
        private IDisposable? _sqlClient;

        public SqlClientHoldlockProbe(
            string connectionString,
            ConcurrentQueue<string> holdlockCommands,
            ConcurrentQueue<string> rangeLocks
        )
        {
            _connectionString = connectionString;
            _holdlockCommands = holdlockCommands;
            _rangeLocks = rangeLocks;
            _armed.Value = true;
            _listeners = System.Diagnostics.DiagnosticListener.AllListeners.Subscribe(this);
        }

        public void OnNext(System.Diagnostics.DiagnosticListener value)
        {
            if (string.Equals(value.Name, "SqlClientDiagnosticListener", StringComparison.Ordinal))
            {
                _sqlClient = value.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (!_armed.Value || value.Value is not IReadOnlyList<KeyValuePair<string, object>> payload)
            {
                return;
            }

            if (string.Equals(value.Key, "Microsoft.Data.SqlClient.WriteCommandBefore", StringComparison.Ordinal))
            {
                var command = payload.Select(static p => p.Value).OfType<SqlCommand>().FirstOrDefault();
                if (
                    command?.CommandText is { } sql
                    && sql.Contains("HOLDLOCK", StringComparison.OrdinalIgnoreCase)
                    && !sql.Contains("sys.dm_tran_locks", StringComparison.OrdinalIgnoreCase)
                )
                {
                    _holdlockCommands.Enqueue(sql);
                }
            }
            else if (string.Equals(value.Key, "Microsoft.Data.SqlClient.WriteCommandAfter", StringComparison.Ordinal))
            {
                var command = payload.Select(static p => p.Value).OfType<SqlCommand>().FirstOrDefault();
                if (
                    command?.Transaction is not null
                    && command.CommandText is { } sql
                    && !sql.Contains("sys.dm_tran_locks", StringComparison.OrdinalIgnoreCase)
                    && (
                        sql.Contains("CronJobOccurrences", StringComparison.OrdinalIgnoreCase)
                        || sql.Contains("CronJobs", StringComparison.OrdinalIgnoreCase)
                        || sql.Contains("WorkflowInstances", StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    using var inspector = new SqlConnection(_connectionString);
                    inspector.Open();
                    using var check = new SqlCommand(
                        "SELECT request_mode FROM sys.dm_tran_locks WHERE resource_database_id = DB_ID() AND request_mode LIKE 'Range%';",
                        inspector
                    );
                    using var reader = check.ExecuteReader();
                    while (reader.Read())
                    {
                        _rangeLocks.Enqueue(reader.GetString(0));
                    }
                }
            }
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            _sqlClient?.Dispose();
            _listeners.Dispose();
        }
    }
}

/// <summary>Runs the claim retry conformance suite on SQL Server, with a genuine deadlock-victim exception.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerClaimRetryConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerClaimRetryConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerClaimRetryConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsClaimRetryConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture
{
    private const int _DeadlockVictimErrorNumber = 1205;

    protected override Exception CreateTransientClaimFailure() => SqlDeadlockVictim.CreateException();

    protected override bool IsInjectedFailure(Exception exception) =>
        exception is SqlException { Number: _DeadlockVictimErrorNumber };
}

/// <summary>
/// Builds a genuine <see cref="SqlException" /> with <c>Number == 1205</c>. Microsoft.Data.SqlClient exposes no
/// public constructor, so the error, its collection, and the exception are assembled through the same internal
/// members the driver itself uses.
/// </summary>
internal static class SqlDeadlockVictim
{
    private const BindingFlags _NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static SqlException CreateException()
    {
        var errorConstructor = typeof(SqlError)
            .GetConstructors(_NonPublicInstance)
            .FirstOrDefault(candidate =>
            {
                var parameters = candidate.GetParameters();

                return parameters.Length == 9
                    && parameters[7].ParameterType == typeof(int)
                    && parameters[8].ParameterType == typeof(Exception);
            })
            ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes the SqlError shape.");

        var error = errorConstructor.Invoke([
            1205,
            (byte)51,
            (byte)13,
            "headless-tests",
            "Transaction (Process ID 51) was deadlocked on lock resources with another process and has been "
                + "chosen as the deadlock victim. Rerun the transaction.",
            string.Empty,
            1,
            0,
            null,
        ]);

        var errors = (SqlErrorCollection?)
            Activator.CreateInstance(
                typeof(SqlErrorCollection),
                _NonPublicInstance,
                binder: null,
                args: null,
                culture: null
            )
            ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes SqlErrorCollection.");
        var add = typeof(SqlErrorCollection).GetMethod("Add", _NonPublicInstance)
            ?? throw new InvalidOperationException(
                "Microsoft.Data.SqlClient no longer exposes SqlErrorCollection.Add."
            );
        add.Invoke(errors, [error]);

        var create = typeof(SqlException).GetMethod(
            "CreateException",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            [typeof(SqlErrorCollection), typeof(string)],
            modifiers: null
        ) ?? throw new InvalidOperationException("Microsoft.Data.SqlClient no longer exposes SqlException factory.");

        return (SqlException)create.Invoke(null, [errors, "17.00.0000"])!;
    }
}

internal sealed class SqlServerNativeClaimsFixture(string connectionString) : IJobsCoordinationFixture
{
    public string ConnectionString { get; } = connectionString;

    public StorageNamingStyle NamingStyle => StorageNamingStyle.PascalCase;

    public string QualifiedTimeJobsTable => "[headless].[TimeJobs]";

    public string QualifiedCronJobsTable => "[headless].[CronJobs]";

    public string QualifiedCronJobOccurrencesTable => "[headless].[CronJobOccurrences]";

    public string QualifyTable(string schema, string table) => $"[{schema}].[{table}]";

    public string UtcNowSqlExpression => "SYSUTCDATETIME()";

    public string UtcNowOffsetSqlExpression(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"DATEADD(second, {seconds}, SYSUTCDATETIME())");

    public string EfTranslatedDatabaseClockSql => "GETUTCDATE()";

    public string LeaseDatabaseClockSql => "SYSUTCDATETIME()";

    public string ResetSql => string.Empty;

    public string CreateProbeTableSql => string.Empty;

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup)
    {
        setup.UseSqlServer(ConnectionString);
    }

    public void ConfigureStore(DbContextOptionsBuilder db)
    {
        db.UseSqlServer(ConnectionString);
    }

    public ISqlDialect Dialect => SqlServerDialect.Instance;

    public void ConfigureClaims(JobsEfCoreOptionBuilder builder)
    {
        builder.UseSqlServerClaims();
    }

    public DbConnection CreateConnection()
    {
        return new SqlConnection(ConnectionString);
    }

    public void ConfigureUnitOfWork(IServiceCollection services)
    {
        services.AddUnitOfWork();
    }

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup)
    {
        setup.UseSqlServer(ConnectionString);
    }

    public Task RunCoordinatedTransactionAsync(
        IServiceProvider services,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException();
    }
}

internal sealed class SqlServerSharedTableJobsDbContext(DbContextOptions<SqlServerSharedTableJobsDbContext> options)
    : JobsDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<SqlServerJobNote>(entity =>
        {
            var jobs = modelBuilder.Entity<TimeJobEntity>().Metadata;
            entity.ToTable(jobs.GetTableName()!, jobs.GetSchema());
            entity.HasOne<TimeJobEntity>().WithOne().HasForeignKey<SqlServerJobNote>(x => x.Id);
            entity.Property(x => x.LeaseNote).HasColumnName("Lease_State");
        });
    }
}

internal sealed class SqlServerJobNote
{
    public Guid Id { get; set; }

    public string? LeaseNote { get; set; }
}

internal sealed class SqlServerMappedJobsDbContext(DbContextOptions<SqlServerMappedJobsDbContext> options)
    : JobsDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<TimeJobEntity>(entity =>
        {
            entity.ToTable("native_time_jobs", "mapped_jobs");
            entity.Property(x => x.Id).HasColumnName("job_id");
            entity.Property(x => x.Status).HasColumnName("job_status");
            // Differs from the name EF Core reads a raw query's lease under (Lease_Holder) in case alone.
            entity.ComplexProperty(x => x.Lease).Property(x => x.Holder).HasColumnName("lease_holder");
            entity.ComplexProperty(x => x.Lease).Property(x => x.ExpiresAt).HasColumnName("lease_until");
            entity.Property(x => x.OnNodeDeath).HasColumnName("death_policy");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_on");
            entity.Property(x => x.ScheduledAt).HasColumnName("run_on");
            entity.Property(x => x.ParentId).HasColumnName("parent_key");
        });
        modelBuilder.Entity<CronJobOccurrenceEntity>(entity =>
        {
            entity.ToTable("native_cron_occurrences", "mapped_jobs");
            entity.Property(x => x.Id).HasColumnName("occurrence_id");
            entity.Property(x => x.Function).HasColumnName("contract_name");
            entity.Property(x => x.ContractVersion).HasColumnName("contract_version");
            entity.Property(x => x.Request).HasColumnName("contract_payload");
            entity.Property(x => x.CorrelationId).HasColumnName("correlation_key");
            entity.Property(x => x.CausationId).HasColumnName("causation_key");
            entity.Property(x => x.Status).HasColumnName("occurrence_status");
            entity.ComplexProperty(x => x.Lease).Property(x => x.Holder).HasColumnName("occurrence_owner");
            entity.Property(x => x.ScheduledAt).HasColumnName("occurrence_time");
            entity.Property(x => x.CronJobId).HasColumnName("cron_key");
            entity.ComplexProperty(x => x.Lease).Property(x => x.ExpiresAt).HasColumnName("occurrence_lease");
            entity.ComplexProperty(x => x.Lease).Property(x => x.Holder).HasColumnName("lease_holder");
            entity.Property(x => x.OnNodeDeath).HasColumnName("occurrence_policy");
            entity.Property(x => x.ElapsedMilliseconds).HasColumnName("elapsed_ms");
            entity.Property(x => x.RetryCount).HasColumnName("retry_count");
            entity.Property(x => x.CreatedAt).HasColumnName("created_on");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_on");
        });
    }
}
