// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlClaimStrategyTests(PostgreSqlJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task locked_candidate_is_skipped_while_an_unlocked_root_is_claimed()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("skip-locked-a");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var locked = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "locked",
                ExecutionTime = FixedInstants.LongPastUtc,
            };
            var available = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "available",
                ExecutionTime = FixedInstants.LongPastUtc.AddMinutes(1),
            };
            await persistence.AddTimeJobsAsync([locked, available], ct);

            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = $"SELECT id FROM {fixture.QualifiedTimeJobsTable} WHERE id = @id FOR UPDATE;";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@id";
                parameter.Value = locked.Id;
                command.Parameters.Add(parameter);
                await command.ExecuteScalarAsync(ct);
            }

            var claimed = await persistence.QueueTimedOutTimeJobsAsync(ct).ToListAsync(ct);
            claimed.Select(x => x.Id).Should().Contain(available.Id).And.NotContain(locked.Id);
            await transaction.RollbackAsync(ct);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public async Task custom_schema_table_and_column_mappings_are_used_by_native_claims()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildMappedHost<PostgreSqlMappedJobsDbContext>("mapped-pg-a", "mapped_jobs");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<PostgreSqlMappedJobsDbContext>(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var job = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "mapped",
                ExecutionTime = FixedInstants.LongPastUtc,
            };
            await persistence.AddTimeJobsAsync([job], ct);

            var claimed = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

            claimed.Should().ContainSingle().Which.Id.Should().Be(job.Id);
            claimed[0].Lease.Holder.Should().NotBeNullOrWhiteSpace();

            var cronId = Guid.NewGuid();
            var fallbackOccurrenceId = Guid.NewGuid();
            var factory = host.Services.GetRequiredService<IDbContextFactory<PostgreSqlMappedJobsDbContext>>();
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
                db.Set<CronJobOccurrenceEntity<CronJobEntity>>()
                    .Add(
                        new CronJobOccurrenceEntity<CronJobEntity>
                        {
                            Id = fallbackOccurrenceId,
                            CronJobId = cronId,
                            Function = "previous-mapped-cron",
                            ContractVersion = "mapped-v1",
                            Request = [7, 8],
                            ExecutionTime = FixedInstants.LongPastUtc,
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
                .QueueCronJobOccurrencesAsync((FixedInstants.FarFutureUtc, [directContext]), ct)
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
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host.StopAsync(cleanup.Token);
            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(cleanup.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP SCHEMA IF EXISTS mapped_jobs CASCADE;";
            await command.ExecuteNonQueryAsync(cleanup.Token);
        }
    }

    [Fact]
    public async Task descendant_stamp_failure_rolls_back_the_root_claim()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("rollback-pg-a");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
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
                ExecutionTime = FixedInstants.LongPastUtc,
                Children = [child],
            };
            await persistence.AddTimeJobsAsync([root], ct);
            await using (var connection = fixture.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText =
                    "CREATE OR REPLACE FUNCTION headless.fail_descendant_claim() RETURNS trigger LANGUAGE plpgsql AS $$ "
                    + "BEGIN IF NEW.function = 'fail-child' AND NEW.lease_holder IS NOT NULL THEN "
                    + "RAISE EXCEPTION 'forced descendant failure'; END IF; RETURN NEW; END $$; "
                    + $"CREATE TRIGGER fail_descendant_claim BEFORE UPDATE ON {fixture.QualifiedTimeJobsTable} "
                    + "FOR EACH ROW EXECUTE FUNCTION headless.fail_descendant_claim();";
                await command.ExecuteNonQueryAsync(ct);
            }

            var claim = async () => await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
            await claim.Should().ThrowAsync<PostgresException>();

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
    public async Task cancellation_before_commit_rolls_back_mutations()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("cancel-pg-a");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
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
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET lease_holder = 'partial' WHERE id = @id;";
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
}

internal sealed class PostgreSqlMappedJobsDbContext(DbContextOptions<PostgreSqlMappedJobsDbContext> options)
    : JobsDbContext<TimeJobEntity, CronJobEntity>(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<TimeJobEntity>(entity =>
        {
            entity.ToTable("native_time_jobs", "mapped_jobs");
            entity.Property(x => x.Id).HasColumnName("job_id");
            entity.Property(x => x.Status).HasColumnName("job_status");
            entity.ComplexProperty(x => x.Lease).Property(x => x.Holder).HasColumnName("owner_key");
            entity.ComplexProperty(x => x.Lease).Property(x => x.ExpiresAt).HasColumnName("lease_until");
            entity.Property(x => x.OnNodeDeath).HasColumnName("death_policy");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_on");
            entity.Property(x => x.ExecutionTime).HasColumnName("run_on");
            entity.Property(x => x.ParentId).HasColumnName("parent_key");
        });
        modelBuilder.Entity<CronJobOccurrenceEntity<CronJobEntity>>(entity =>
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
            entity.Property(x => x.ExecutionTime).HasColumnName("occurrence_time");
            entity.Property(x => x.CronJobId).HasColumnName("cron_key");
            entity.ComplexProperty(x => x.Lease).Property(x => x.ExpiresAt).HasColumnName("occurrence_lease");
            entity.Property(x => x.OnNodeDeath).HasColumnName("occurrence_policy");
            entity.Property(x => x.ElapsedTime).HasColumnName("elapsed_ms");
            entity.Property(x => x.RetryCount).HasColumnName("retry_count");
            entity.Property(x => x.CreatedAt).HasColumnName("created_on");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_on");
        });
    }
}

/// <summary>Runs the claim retry conformance suite on PostgreSQL, with the driver's deadlock-detected exception.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlClaimRetryConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : PostgreSqlClaimRetryConformanceTestsBase<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>The PostgreSql overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class PostgreSqlClaimRetryConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsClaimRetryConformanceTests<TFixture>(fixture)
    where TFixture : PostgreSqlJobsCoordinationFixture
{
    protected override Exception CreateTransientClaimFailure() =>
        new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);

    protected override bool IsInjectedFailure(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected };

    [Fact]
    public async Task a_claim_statement_that_ran_past_its_timeout_is_not_repeated()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("claim-timeout", start: false, cancellationToken: ct);
        var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var attempts = 0;

        var claim = () =>
            JobsClaimRetry.RunAsync(
                "jobs.test_timeout",
                factory,
                async (attempt, token) =>
                {
                    attempts++;
                    await using var claimTransaction = await JobsClaimTransaction<JobsDbContext>.CreateAsync(
                        factory,
                        attempt,
                        token
                    );
                    await using var command = claimTransaction.DbContext.Database.GetDbConnection().CreateCommand();
                    command.Transaction = claimTransaction.Transaction.GetDbTransaction();
                    command.CommandText = "SELECT 1 FROM pg_sleep(30);";
                    command.CommandTimeout = 1;

                    return await command.ExecuteScalarAsync(token);
                },
                TimeProvider.System,
                NullLogger.Instance,
                ct
            );

        (await claim.Should().ThrowAsync<NpgsqlException>()).Which.InnerException.Should().BeOfType<TimeoutException>();
        attempts.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task loading_claimed_rows_does_not_repeat_a_load_that_ran_past_its_timeout(bool cron)
    {
        var ct = AbortToken;
        // Only a load selects the culture, so the statements that grant the claim pass through.
        var fault = new FirstCommandTimeoutInterceptor("culture");
        await using var host = await Fixture.StartHostAsync(
            "load-timeout",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            useNativeClaims: true,
            interceptor: fault,
            cancellationToken: ct
        );
        var id = cron ? await SeedOccurrenceAsync(host.Persistence, ct) : await SeedTimeJobAsync(host.Persistence, ct);
        fault.Arm();

        Func<Task> load = cron
            ? async () => await host.Persistence.AcquireImmediateCronOccurrencesAsync([id], ct)
            : async () => await host.Persistence.AcquireImmediateTimeJobsAsync([id], ct);

        await load.Should().ThrowAsync<NpgsqlException>();
        fault.Commands.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task loading_fallback_claimed_rows_does_not_repeat_a_load_that_ran_past_its_timeout(bool cron)
    {
        var ct = AbortToken;
        var fault = new FirstCommandTimeoutInterceptor("culture");
        await using var host = await Fixture.StartHostAsync(
            "fallback-load-timeout",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            useNativeClaims: true,
            interceptor: fault,
            cancellationToken: ct
        );
        _ = cron ? await SeedOccurrenceAsync(host.Persistence, ct) : await SeedTimeJobAsync(host.Persistence, ct);
        fault.Arm();

        Func<Task> claim = cron
            ? async () => await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct)
            : async () => await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        await claim.Should().ThrowAsync<NpgsqlException>();
        fault.Commands.Should().Be(1);
    }

    [Fact]
    public async Task a_store_write_that_ran_past_its_timeout_is_not_replayed()
    {
        var ct = AbortToken;
        var fault = new FirstCommandTimeoutInterceptor("UPDATE");
        await using var host = await Fixture.StartHostAsync(
            "store-timeout",
            start: false,
            interceptor: fault,
            cancellationToken: ct
        );
        var id = await SeedTimeJobAsync(host.Persistence, ct);
        fault.Arm();

        var cancel = () => host.Persistence.RequestTimeJobCancellationAsync(id, ct);

        await cancel.Should().ThrowAsync<NpgsqlException>();
        fault.Commands.Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(id, ct))!.Status.Should().Be(JobStatus.Idle);
    }

    /// <summary>
    /// Fails the first command whose text contains <paramref name="marker" /> after <see cref="Arm" />, with the fault
    /// Npgsql raises for a command that ran past its timeout, and counts every such command.
    /// </summary>
    private sealed class FirstCommandTimeoutInterceptor(string marker) : DbCommandInterceptor
    {
        private int _armed;
        private int _commands;

        public int Commands => Volatile.Read(ref _commands);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            _FailFirst(command);

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            _FailFirst(command);

            return ValueTask.FromResult(result);
        }

        private void _FailFirst(DbCommand command)
        {
            if (
                Volatile.Read(ref _armed) == 1
                && command.CommandText.Contains(marker, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _commands) == 1
            )
            {
                throw new NpgsqlException(
                    "Exception while reading from stream",
                    new TimeoutException("Timeout during reading attempt")
                );
            }
        }
    }
}
