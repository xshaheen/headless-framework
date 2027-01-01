// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

/// <summary>
/// The scheduled retention of a partitioned audit log, on raw and Entity Framework storage. Every run goes through the
/// application login, which owns nothing, cannot delete a row, and holds only <c>EXECUTE</c> on the partition functions.
/// </summary>
[Collection<PostgreSqlAuditLogRolesFixture>]
public sealed class PostgreSqlAuditLogPartitionRetentionTests(PostgreSqlAuditLogRolesFixture fixture) : TestBase
{
    private const string _RawSchema = "audit_log_pg_retention";
    private const string _EfSchema = PartitionedAuditDbContext.Schema;
    private const string _Table = "audit_log_entries";
    private const string _App = PostgreSqlAuditLogRolesFixture.App;
    private const string _PartitionsTarget = "audit_log.partitions";

    // Years after the months that provisioning or the migration created by the server's clock.
    private static readonly DateTimeOffset _Now = new(2040, 5, 20, 12, 0, 0, TimeSpan.Zero);

    public enum Storage
    {
        Raw,
        EntityFramework,
    }

    [Theory]
    [InlineData(Storage.Raw)]
    [InlineData(Storage.EntityFramework)]
    public async Task should_create_the_missing_months_and_drop_none_when_the_window_is_unset(Storage storage)
    {
        // given
        await using var log = await _CreatePartitionedAsync(storage, _Now, monthsAhead: 12);
        var before = await _PartitionsAsync(log);

        // when
        var summary = await log.Runner.RunAllAsync(AbortToken);
        var after = await _PartitionsAsync(log);
        await log.Runner.RunAllAsync(AbortToken);

        // then
        summary.HasFailures.Should().BeFalse();
        _Outcome(summary, "audit_log").Status.Should().Be(RetentionTargetStatus.Skipped);
        _Outcome(summary, _PartitionsTarget).Status.Should().Be(RetentionTargetStatus.Succeeded);
        after
            .Should()
            .Equal(before.Concat(Enumerable.Range(0, 13).Select(month => _PartitionOf(_Now.AddMonths(month)))));
        (await _PartitionsAsync(log)).Should().Equal(after);
    }

    [Theory]
    [InlineData(Storage.Raw)]
    [InlineData(Storage.EntityFramework)]
    public async Task should_drop_expired_months_and_keep_every_row_of_a_month_it_keeps(Storage storage)
    {
        // given - a row past the window, in the current month
        await using var log = await _CreatePartitionedAsync(
            storage,
            _Now,
            monthsAhead: 1,
            window: TimeSpan.FromDays(5)
        );
        var expired = await _PartitionsAsync(log);
        await log.Runner.RunAsync(_PartitionsTarget, AbortToken);
        await _InsertAsync(log, _Now.AddDays(-15), "past.the.window");

        // when
        var summary = await log.Runner.RunAllAsync(AbortToken);

        // then
        expired.Should().HaveCount(2);
        summary.HasFailures.Should().BeFalse();
        _Outcome(summary, "audit_log").DroppedPartitionCount.Should().Be(2);
        summary.TotalDeletedCount.Should().Be(0);
        (await _PartitionsAsync(log)).Should().Equal(_PartitionOf(_Now), _PartitionOf(_Now.AddMonths(1)));
        (await _ActionsAsync(log)).Should().Equal("past.the.window");
    }

    [Theory]
    [InlineData(Storage.Raw)]
    [InlineData(Storage.EntityFramework)]
    public async Task should_report_a_refused_drop_as_failed_and_still_create_the_missing_months(Storage storage)
    {
        // given - the login may create months, and not drop them
        await using var log = await _CreatePartitionedAsync(
            storage,
            _Now,
            monthsAhead: 1,
            window: TimeSpan.FromDays(365)
        );
        var before = await _PartitionsAsync(log);
        await _ExecuteAsOwnerAsync(
            $"""REVOKE EXECUTE ON FUNCTION "{log.Schema}"."{_Table}_drop_partitions" FROM "{_App}";"""
        );

        // when
        var summary = await log.Runner.RunAllAsync(AbortToken);

        // then
        var drop = _Outcome(summary, "audit_log");
        drop.Status.Should().Be(RetentionTargetStatus.Failed);
        drop.Error.Should()
            .BeOfType<PostgresException>()
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
        _Outcome(summary, _PartitionsTarget).Status.Should().Be(RetentionTargetStatus.Succeeded);
        (await _PartitionsAsync(log))
            .Should()
            .Equal(before.Append(_PartitionOf(_Now)).Append(_PartitionOf(_Now.AddMonths(1))));
    }

    [Theory]
    [InlineData(Storage.Raw)]
    [InlineData(Storage.EntityFramework)]
    public async Task should_drop_at_the_minimum_retention_when_the_app_clock_runs_ahead_by_less_than_an_hour(
        Storage storage
    )
    {
        // given - months that ended long before the floor, which the drop function checks by the server's clock
        var minimumRetention = TimeSpan.FromDays(30);
        var serverNow = await PostgreSqlTestDatabase.ServerNowAsync(fixture.ConnectionString, AbortToken);
        await using var log = await _CreatePartitionedAsync(
            storage,
            serverNow.AddDays(-150),
            monthsAhead: 1,
            minimumRetention: minimumRetention
        );
        await log.EnsureAsync(AbortToken);
        var before = await _PartitionsAsync(log);
        log.Clock.SetUtcNow(serverNow.AddMinutes(50));

        // when
        var dropped = await log.DropExpiredAsync(minimumRetention, AbortToken);
        var newerThanTheFloor = () => log.DropExpiredAsync(minimumRetention - TimeSpan.FromHours(2), AbortToken);

        // then
        dropped.Should().Be(2);
        (await _PartitionsAsync(log)).Should().Equal(before.Skip(2));
        (await newerThanTheFloor.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Theory]
    [InlineData(Storage.Raw)]
    [InlineData(Storage.EntityFramework)]
    public async Task should_keep_a_month_until_an_hour_after_it_leaves_the_retention_period(Storage storage)
    {
        // given - May 2040 is the newest month, and ends on 1 June
        await using var log = await _CreatePartitionedAsync(storage, _Now, monthsAhead: 0);
        await log.EnsureAsync(AbortToken);
        var period = TimeSpan.FromDays(10);
        var leaves = new DateTimeOffset(2040, 6, 11, 0, 0, 0, TimeSpan.Zero);
        log.Clock.SetUtcNow(leaves.AddMinutes(59));
        await log.DropExpiredAsync(period, AbortToken);
        var insideTheHour = await _PartitionsAsync(log);

        // when
        log.Clock.SetUtcNow(leaves.AddHours(1));
        var dropped = await log.DropExpiredAsync(period, AbortToken);

        // then
        insideTheHour.Should().Equal(_PartitionOf(_Now));
        dropped.Should().Be(1);
        (await _PartitionsAsync(log)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_purge_rows_and_create_nothing_when_raw_storage_is_not_partitioned()
    {
        // given
        using var host = await PostgreSqlTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _RawSchema,
            configureBuilder: builder =>
            {
                builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
                builder.Services.Configure<AuditLogRetentionOptions>(o => o.Window = TimeSpan.FromDays(5));
            },
            cancellationToken: AbortToken
        );
        await PostgreSqlTestDatabase.SaveAsync(host, _Now.AddDays(-15), "expired", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, _Now, "recent", AbortToken);
        var runner = host.Services.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);
        var byName = await runner.RunAsync(_PartitionsTarget, AbortToken);

        // then
        _Outcome(summary, "audit_log").DeletedCount.Should().Be(1);
        _Outcome(summary, _PartitionsTarget).Status.Should().Be(RetentionTargetStatus.Skipped);
        byName.Status.Should().Be(RetentionTargetStatus.Succeeded);
        (await PostgreSqlTestDatabase.ActionsAsync(fixture.ConnectionString, _RawSchema, _Table, AbortToken))
            .Should()
            .Equal("recent");
    }

    [Fact]
    public async Task should_purge_rows_and_create_nothing_when_entity_framework_storage_is_not_partitioned()
    {
        // given
        await using var services = await _MigrateAsync<AppendOnlyAuditDbContext>(
            AppendOnlyAuditDbContext.Schema,
            new FakeTimeProvider(_Now),
            window: TimeSpan.FromDays(5)
        );
        await EntityFrameworkAuditLogServices.AddAsync<AppendOnlyAuditDbContext>(
            services,
            AbortToken,
            ("expired", _Now.UtcDateTime.AddDays(-15)),
            ("recent", _Now.UtcDateTime)
        );

        // when
        var summary = await services.GetRequiredService<IRetentionRunner>().RunAllAsync(AbortToken);
        await services.SeedAsync(AbortToken);
        var state = await _VerifySeedAsync(services);

        // then
        summary.HasFailures.Should().BeFalse();
        _Outcome(summary, "audit_log").DeletedCount.Should().Be(1);
        state.Should().Be(SeedState.Current);
        (
            await PostgreSqlTestDatabase.ActionsAsync(
                fixture.ConnectionString,
                AppendOnlyAuditDbContext.Schema,
                _Table,
                AbortToken
            )
        )
            .Should()
            .Equal("recent");
    }

    [Fact]
    public async Task should_leave_a_table_partitioned_without_the_framework_functions_to_the_row_purge()
    {
        // given - an application that keeps the partitions with a tool of its own
        await using var services = await _MigrateAsync<PartitionedAuditDbContext>(
            _EfSchema,
            new FakeTimeProvider(_Now),
            window: TimeSpan.FromDays(5)
        );
        await _ExecuteAsOwnerAsync(
            $"""
            DROP FUNCTION "{_EfSchema}"."{_Table}_ensure_partitions";
            DROP FUNCTION "{_EfSchema}"."{_Table}_drop_partitions";
            """
        );
        var before = await PostgreSqlTestDatabase.PartitionsAsync(
            fixture.ConnectionString,
            _EfSchema,
            _Table,
            AbortToken
        );
        var serverNow = await PostgreSqlTestDatabase.ServerNowAsync(fixture.ConnectionString, AbortToken);
        await EntityFrameworkAuditLogServices.AddAsync<PartitionedAuditDbContext>(
            services,
            AbortToken,
            ("expired", serverNow.UtcDateTime)
        );

        // when
        var summary = await services.GetRequiredService<IRetentionRunner>().RunAllAsync(AbortToken);

        // then
        summary.HasFailures.Should().BeFalse();
        _Outcome(summary, "audit_log").DeletedCount.Should().Be(1);
        (await PostgreSqlTestDatabase.PartitionsAsync(fixture.ConnectionString, _EfSchema, _Table, AbortToken))
            .Should()
            .Equal(before);
    }

    [Fact]
    public async Task should_create_the_missing_months_in_the_seed_step_and_none_the_second_time()
    {
        // given
        await using var log = await _CreatePartitionedAsync(Storage.EntityFramework, _Now, monthsAhead: 12);
        var before = await _PartitionsAsync(log);
        var stateBefore = await _VerifySeedAsync(log.Services);

        // when
        await log.Services.SeedAsync(AbortToken);
        var seeded = await _PartitionsAsync(log);
        var stateAfter = await _VerifySeedAsync(log.Services);
        await log.Services.SeedAsync(AbortToken);

        // then
        stateBefore.Should().Be(SeedState.Stale);
        stateAfter.Should().Be(SeedState.Current);
        seeded
            .Should()
            .Equal(before.Concat(Enumerable.Range(0, 13).Select(month => _PartitionOf(_Now.AddMonths(month)))));
        (await _PartitionsAsync(log)).Should().Equal(seeded);
    }

    [Fact]
    public async Task should_not_claim_the_months_exist_before_the_migration_created_the_table()
    {
        // given
        await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, _EfSchema, AbortToken);
        await using var services = EntityFrameworkAuditLogServices.Create<PartitionedAuditDbContext>(
            fixture.OwnerConnectionString,
            _EfSchema,
            retryOnFailure: true
        );

        // when
        await services.SeedAsync(AbortToken);
        var state = await _VerifySeedAsync(services);

        // then
        state.Should().Be(SeedState.Unknown);
    }

    private static RetentionTargetOutcome _Outcome(RetentionRunSummary summary, string name) =>
        summary.Outcomes.Should().ContainSingle(outcome => outcome.Name == name).Subject;

    private static string _PartitionOf(DateTimeOffset instant) =>
        string.Create(CultureInfo.InvariantCulture, $"{_Table}_{instant.UtcDateTime:yyyy_MM}");

    private static async Task<SeedState> _VerifySeedAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var seeder = scope
            .ServiceProvider.GetServices<ISeeder>()
            .Should()
            .ContainSingle(s => s.Name == SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName)
            .Subject;

        return await seeder.VerifyAsync(AbortToken);
    }

    private Task<List<string>> _PartitionsAsync(PartitionedLog log) =>
        PostgreSqlTestDatabase.PartitionsAsync(fixture.ConnectionString, log.Schema, _Table, AbortToken);

    private Task<List<string>> _ActionsAsync(PartitionedLog log) =>
        PostgreSqlTestDatabase.ActionsAsync(fixture.ConnectionString, log.Schema, _Table, AbortToken);

    private Task _ExecuteAsOwnerAsync(string sql) =>
        PostgreSqlTestDatabase.ExecuteAsync(fixture.OwnerConnectionString, sql, AbortToken);

    private async Task _InsertAsync(PartitionedLog log, DateTimeOffset createdAt, string action)
    {
        await using var scope = log.Services.CreateAsyncScope();

        if (log.Storage is Storage.EntityFramework)
        {
            await EntityFrameworkAuditLogServices.AddAsync<PartitionedAuditDbContext>(
                log.Services,
                AbortToken,
                (action, createdAt.UtcDateTime)
            );

            return;
        }

        await scope
            .ServiceProvider.GetRequiredService<IAuditLogStore>()
            .SaveAsync(
                [new AuditLogEntryData { Action = action, CreatedAt = createdAt }],
                savingContext: new object(),
                AbortToken
            );
    }

    /// <summary>
    /// Creates the log as the owner, with the server's current month and the next one, and returns the application
    /// login's services. That login cannot delete rows, so a row purge fails instead of passing for a drop.
    /// </summary>
    private async Task<PartitionedLog> _CreatePartitionedAsync(
        Storage storage,
        DateTimeOffset now,
        int monthsAhead,
        TimeSpan? window = null,
        TimeSpan? minimumRetention = null
    )
    {
        var clock = new FakeTimeProvider(now);
        var schema = storage is Storage.Raw ? _RawSchema : _EfSchema;

        if (storage is Storage.EntityFramework)
        {
            await using var owner = await _MigrateAsync<PartitionedAuditDbContext>(schema, clock);

            if (minimumRetention is not null)
            {
                // What a later migration that only raises the floor runs.
                var migration = new MigrationBuilder(HeadlessStorageNaming.NpgsqlEfProviderName);
                migration.AddHeadlessPostgreSqlAuditLogPartitions(
                    schema: schema,
                    monthsAhead: 1,
                    minimumRetention: minimumRetention
                );
                await _ExecuteAsOwnerAsync(((SqlOperation)migration.Operations[0]).Sql);
            }
        }
        else
        {
            await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, schema, AbortToken);
            var serverNow = await PostgreSqlTestDatabase.ServerNowAsync(fixture.ConnectionString, AbortToken);
            using var owner = await PostgreSqlTestDatabase.StartHostAsync(
                fixture.OwnerConnectionString,
                schema,
                options => _Configure(options, 1, minimumRetention),
                configureBuilder: builder =>
                    builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(serverNow)),
                dropSchema: false,
                cancellationToken: AbortToken
            );
            await _ExecuteAsOwnerAsync(
                $"""
                GRANT USAGE ON SCHEMA "{schema}" TO "{_App}";
                GRANT SELECT, INSERT ON "{schema}"."{_Table}" TO "{_App}";
                """
            );
            await _ExecuteAsOwnerAsync(
                PostgreSqlAuditLogPartitionFunctions.GrantExecuteStatement(_App, schema: schema)
            );
        }

        await _ExecuteAsOwnerAsync($"""REVOKE DELETE ON "{schema}"."{_Table}" FROM "{_App}";""");

        if (storage is Storage.EntityFramework)
        {
            var services = EntityFrameworkAuditLogServices.Create<PartitionedAuditDbContext>(
                fixture.AppConnectionString,
                schema,
                retryOnFailure: true,
                options => options.PartitionMonthsAhead = monthsAhead,
                clock,
                configureServices: s => s.Configure<AuditLogRetentionOptions>(o => o.Window = window)
            );

            return new(storage, schema, clock, services, services);
        }

        var host = PostgreSqlTestDatabase.CreateHost(
            fixture.AppConnectionString,
            schema,
            options => _Configure(options, monthsAhead, minimumRetention),
            configureBuilder: builder =>
            {
                builder.Services.AddSingleton<TimeProvider>(clock);
                builder.Services.Configure<AuditLogRetentionOptions>(o => o.Window = window);
            },
            setupResources: false
        );

        return new(storage, schema, clock, host.Services, host);
    }

    private static void _Configure(AuditLogStorageOptions options, int monthsAhead, TimeSpan? minimumRetention)
    {
        options.Partitioning = AuditLogPartitioning.Monthly;
        options.PartitionMonthsAhead = monthsAhead;
        options.MinimumRetention = minimumRetention;
    }

    private async Task<ServiceProvider> _MigrateAsync<TContext>(
        string schema,
        TimeProvider clock,
        TimeSpan? window = null
    )
        where TContext : DbContext
    {
        await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, schema, AbortToken);
        var services = EntityFrameworkAuditLogServices.Create<TContext>(
            fixture.OwnerConnectionString,
            schema,
            retryOnFailure: true,
            clock: clock,
            configureServices: s => s.Configure<AuditLogRetentionOptions>(o => o.Window = window)
        );
        await EntityFrameworkAuditLogServices.MigrateAsync<TContext>(services, targetMigration: null, AbortToken);

        return services;
    }

    private sealed record PartitionedLog(
        Storage Storage,
        string Schema,
        FakeTimeProvider Clock,
        IServiceProvider Services,
        IDisposable Owner
    ) : IAsyncDisposable
    {
        public IRetentionRunner Runner => Services.GetRequiredService<IRetentionRunner>();

        public Task<int> EnsureAsync(CancellationToken cancellationToken) =>
            Storage is Storage.Raw
                ? Services.GetRequiredService<IAuditLogPartitions<object>>().EnsureAsync(cancellationToken)
                : Services
                    .GetRequiredService<IAuditLogPartitions<PartitionedAuditDbContext>>()
                    .EnsureAsync(cancellationToken);

        public Task<int> DropExpiredAsync(TimeSpan olderThan, CancellationToken cancellationToken) =>
            Storage is Storage.Raw
                ? Services
                    .GetRequiredService<IAuditLogPartitions<object>>()
                    .DropExpiredAsync(olderThan, cancellationToken)
                : Services
                    .GetRequiredService<IAuditLogPartitions<PartitionedAuditDbContext>>()
                    .DropExpiredAsync(olderThan, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            if (Owner is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
            else
            {
                Owner.Dispose();
            }
        }
    }
}
