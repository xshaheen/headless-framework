// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.AuditLog;
using Headless.Hosting;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogPartitioningTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    private const string _Schema = "audit_log_pg_partitions";
    private const string _Table = "audit_log_entries";

    // A fixed clock far from the server's own date: the partitions follow the application's clock, and no test can
    // straddle a real month boundary.
    private static readonly DateTimeOffset _Now = new(2031, 5, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_create_partitioned_table_and_add_only_missing_months_when_ensured_again()
    {
        // given
        var clock = new FakeTimeProvider(_Now);
        using var host = await _StartHostAsync(clock, monthsAhead: 2);
        var partitions = host.Services.GetRequiredService<IAuditLogPartitions<object>>();

        // then — initial partitioned table holds current month and months ahead
        (await _RelationKindAsync(_Table)).Should().Be('p');
        (await _PartitionsAsync())
            .Should()
            .Equal("audit_log_entries_2031_05", "audit_log_entries_2031_06", "audit_log_entries_2031_07");

        // when
        var sameMonth = await partitions.EnsureAsync(AbortToken);
        await host.Services.ProvisionResourcesAsync(AbortToken);
        var afterProvision = await _PartitionsAsync();
        clock.SetUtcNow(_Now.AddMonths(1));
        var nextMonth = await partitions.EnsureAsync(AbortToken);

        // then
        sameMonth.Should().Be(0);
        afterProvision.Should().HaveCount(3);
        nextMonth.Should().Be(1);
        (await _PartitionsAsync()).Should().HaveCount(4).And.Contain("audit_log_entries_2031_08");
    }

    [Fact]
    public async Task should_store_each_entry_in_the_partition_of_its_month()
    {
        // given
        using var host = await _StartHostAsync(new FakeTimeProvider(_Now), monthsAhead: 2);

        // when
        await PostgreSqlTestDatabase.SaveAsync(host, _Now, "may", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(
            host,
            new DateTimeOffset(2031, 6, 1, 0, 0, 0, TimeSpan.Zero),
            "june.first.instant",
            AbortToken
        );
        await PostgreSqlTestDatabase.SaveAsync(
            host,
            new DateTimeOffset(2031, 6, 30, 23, 59, 59, TimeSpan.Zero),
            "june.last.second",
            AbortToken
        );

        // then
        (await _ActionsInAsync("audit_log_entries_2031_05")).Should().Equal("may");
        (await _ActionsInAsync("audit_log_entries_2031_06")).Should().Equal("june.first.instant", "june.last.second");
    }

    [Fact]
    public async Task should_provision_the_default_fake_month_before_the_first_audited_write()
    {
        using var host = await _StartHostAsync(new FakeTimeProvider(), monthsAhead: 0);
        await using var scope = host.Services.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<object>>();
        await writer.WriteAsync(new AuditLogWriteRequest { Action = "test.started" }, AbortToken);

        (await _PartitionsAsync()).Should().Equal("audit_log_entries_2000_01");
        (await _ActionsInAsync("audit_log_entries_2000_01")).Should().Equal("test.started");
    }

    [Fact]
    public async Task should_refuse_an_entry_whose_month_has_no_partition()
    {
        // given
        using var host = await _StartHostAsync(new FakeTimeProvider(_Now), monthsAhead: 0);

        // when
        var act = async () =>
            await PostgreSqlTestDatabase.SaveAsync(host, _Now.AddMonths(1), "no.partition", AbortToken);

        // then - no default partition catches it
        (await act.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.CheckViolation);
        (await _ActionsInAsync(_Table)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_partition_horizon_health_as_healthy_degraded_and_unhealthy()
    {
        var clock = new FakeTimeProvider(_Now);
        await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, _Schema, AbortToken);

        using var host = PostgreSqlTestDatabase.CreateHost(
            fixture.ConnectionString,
            _Schema,
            configureStorage: options =>
            {
                options.TableName = _Table;
                options.Partitioning = AuditLogPartitioning.Monthly;
                options.PartitionMonthsAhead = 2;
            },
            configureBuilder: builder =>
            {
                builder.Services.AddSingleton<TimeProvider>(clock);
                builder.Services.AddHealthChecks().AddPostgreSqlAuditLogPartitions();
            },
            setupResources: false
        );
        await host.Services.ProvisionResourcesAsync(AbortToken);
        await host.StartAsync(AbortToken);
        // The aggregate health report includes the background resource readiness check.
        await host.Services.WaitForWarmupAsync(AbortToken);

        var healthChecks = host.Services.GetRequiredService<HealthCheckService>();

        // 1. All 3 partitions (May, June, July) exist -> Healthy.
        (await healthChecks.CheckHealthAsync(AbortToken)).Status.Should().Be(HealthStatus.Healthy);

        // 2. Detach the attached current-month partition (leaving the standalone table in the same schema) ->
        //    the horizon check must read pg_inherits and treat the detached month as missing, and ensure_partitions
        //    must fail with duplicate_table instead of silently skipping the detached table.
        await PostgreSqlTestDatabase.ExecuteAsync(
            fixture.ConnectionString,
            $"""ALTER TABLE "{_Schema}"."{_Table}" DETACH PARTITION "{_Schema}"."audit_log_entries_2031_05";""",
            AbortToken
        );
        var detached = await healthChecks.CheckHealthAsync(AbortToken);
        detached.Status.Should().Be(HealthStatus.Unhealthy);
        detached
            .Entries[AuditLogPostgreSqlHealthChecksExtensions.DefaultPartitionsCheckName]
            .Data["missing"]
            .Should()
            .BeEquivalentTo(new[] { "audit_log_entries_2031_05" });

        var ensureOnDetached = () =>
            host.Services.GetRequiredService<IAuditLogPartitions<object>>().EnsureAsync(AbortToken);
        (await ensureOnDetached.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.DuplicateTable);

        // Re-attach May so the remaining horizon transitions run from a clean state.
        await PostgreSqlTestDatabase.ExecuteAsync(
            fixture.ConnectionString,
            $"""ALTER TABLE "{_Schema}"."{_Table}" ATTACH PARTITION "{_Schema}"."audit_log_entries_2031_05" FOR VALUES FROM ('2031-05-01') TO ('2031-06-01');""",
            AbortToken
        );
        (await healthChecks.CheckHealthAsync(AbortToken)).Status.Should().Be(HealthStatus.Healthy);

        // 3. Advance clock to June 10 (needs June, July, August; August is missing) -> Degraded.
        clock.SetUtcNow(new DateTimeOffset(2031, 6, 10, 12, 0, 0, TimeSpan.Zero));
        var degraded = await healthChecks.CheckHealthAsync(AbortToken);
        degraded.Status.Should().Be(HealthStatus.Degraded);
        degraded
            .Entries[AuditLogPostgreSqlHealthChecksExtensions.DefaultPartitionsCheckName]
            .Data["missing"]
            .Should()
            .BeEquivalentTo(new[] { "audit_log_entries_2031_08" });

        // 4. Advance clock to August 10 (current month August is missing, no DEFAULT partition) -> Unhealthy.
        clock.SetUtcNow(new DateTimeOffset(2031, 8, 10, 12, 0, 0, TimeSpan.Zero));
        (await healthChecks.CheckHealthAsync(AbortToken)).Status.Should().Be(HealthStatus.Unhealthy);

        // 5. Add a DEFAULT partition -> missing current month degrades instead of failing unhealthy.
        await PostgreSqlTestDatabase.ExecuteAsync(
            fixture.ConnectionString,
            $"""CREATE TABLE "{_Schema}"."{_Table}_default" PARTITION OF "{_Schema}"."{_Table}" DEFAULT;""",
            AbortToken
        );
        (await healthChecks.CheckHealthAsync(AbortToken)).Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    public async Task should_provision_manage_partitions_and_check_health_via_password_stripped_shared_datasource()
    {
        var clock = new FakeTimeProvider(_Now);
        await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, _Schema, AbortToken);

        var csb = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { PersistSecurityInfo = false };
        await using var dataSource = NpgsqlDataSource.Create(csb.ConnectionString);

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddPostgreSqlSql(dataSource);
        builder.Services.AddHeadlessAuditLog(setup =>
            setup
                .ConfigureStorage(options =>
                {
                    options.Schema = _Schema;
                    options.TableName = _Table;
                    options.Partitioning = AuditLogPartitioning.Monthly;
                    options.PartitionMonthsAhead = 1;
                })
                .UsePostgreSql()
        );
        builder.Services.AddHealthChecks().AddPostgreSqlAuditLogPartitions();

        using var host = builder.Build();
        await host.Services.ProvisionResourcesAsync(AbortToken);
        await host.StartAsync(AbortToken);
        await host.Services.WaitForWarmupAsync(AbortToken);

        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(AbortToken);
        report.Status.Should().Be(HealthStatus.Healthy);
        report
            .Entries[AuditLogPostgreSqlHealthChecksExtensions.DefaultPartitionsCheckName]
            .Status.Should()
            .Be(HealthStatus.Healthy);
        report.Entries["sql-postgresql"].Status.Should().Be(HealthStatus.Healthy);

        clock.SetUtcNow(_Now.AddMonths(1));
        var added = await host.Services.GetRequiredService<IAuditLogPartitions<object>>().EnsureAsync(AbortToken);
        added.Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_changes_made_straight_to_a_partition_when_append_only()
    {
        // given
        using var host = await _StartHostAsync(new FakeTimeProvider(_Now), monthsAhead: 0, appendOnly: true);
        await PostgreSqlTestDatabase.SaveAsync(host, _Now, "entity.created", AbortToken);
        string[] statements =
        [
            $"""UPDATE "{_Schema}"."audit_log_entries_2031_05" SET "action" = 'tampered';""",
            $"""DELETE FROM "{_Schema}"."audit_log_entries_2031_05";""",
            $"""TRUNCATE "{_Schema}"."audit_log_entries_2031_05";""",
            $"""TRUNCATE "{_Schema}"."audit_log_entries";""",
        ];

        // when / then
        foreach (var statement in statements)
        {
            var act = () => PostgreSqlTestDatabase.ExecuteAsync(fixture.ConnectionString, statement, AbortToken);
            (await act.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should()
                .Be(PostgresErrorCodes.InsufficientPrivilege);
        }

        (await _ActionsInAsync(_Table)).Should().Equal("entity.created");
    }

    [Fact]
    public async Task should_guard_a_partition_created_later_against_truncate()
    {
        // given
        var clock = new FakeTimeProvider(_Now);
        using var host = await _StartHostAsync(clock, monthsAhead: 0, appendOnly: true);
        clock.SetUtcNow(_Now.AddMonths(1));
        await host.Services.GetRequiredService<IAuditLogPartitions<object>>().EnsureAsync(AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, clock.GetUtcNow(), "june", AbortToken);

        // when
        var act = () =>
            PostgreSqlTestDatabase.ExecuteAsync(
                fixture.ConnectionString,
                $"""TRUNCATE "{_Schema}"."audit_log_entries_2031_06";""",
                AbortToken
            );

        // then
        (await act.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
        (await _ActionsInAsync("audit_log_entries_2031_06")).Should().Equal("june");
    }

    [Fact]
    public async Task should_guard_the_partitions_that_exist_when_append_only_is_turned_on_later()
    {
        // given - a partitioned table that was provisioned without the trigger
        using (var first = await _StartHostAsync(new FakeTimeProvider(_Now), monthsAhead: 1))
        {
            await PostgreSqlTestDatabase.SaveAsync(first, _Now, "written.before", AbortToken);
        }

        // when - the next release turns append-only on and provisions again
        using var host = await _StartHostAsync(
            new FakeTimeProvider(_Now),
            monthsAhead: 1,
            appendOnly: true,
            dropSchema: false
        );
        var act = () =>
            PostgreSqlTestDatabase.ExecuteAsync(
                fixture.ConnectionString,
                $"""TRUNCATE "{_Schema}"."audit_log_entries_2031_05";""",
                AbortToken
            );

        // then
        (await act.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
        (await _ActionsInAsync(_Table)).Should().Equal("written.before");
    }

    [Fact]
    public async Task should_drop_only_the_months_that_ended_before_the_retention_period()
    {
        // given - January through March, then May through July
        var clock = new FakeTimeProvider(new DateTimeOffset(2031, 1, 10, 0, 0, 0, TimeSpan.Zero));
        using var host = await _StartHostAsync(clock, monthsAhead: 2, appendOnly: true);
        await PostgreSqlTestDatabase.SaveAsync(host, clock.GetUtcNow(), "january", AbortToken);
        clock.SetUtcNow(_Now);
        var partitions = host.Services.GetRequiredService<IAuditLogPartitions<object>>();
        await partitions.EnsureAsync(AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, _Now, "may", AbortToken);

        // when - the cutoff is 11 March, inside March
        var dropped = await partitions.DropExpiredAsync(TimeSpan.FromDays(60), AbortToken);
        var again = await partitions.DropExpiredAsync(TimeSpan.FromDays(60), AbortToken);

        // then - March still holds days inside the retention period, so it stays whole
        dropped.Should().Be(2);
        again.Should().Be(0);
        (await _PartitionsAsync())
            .Should()
            .Equal(
                "audit_log_entries_2031_03",
                "audit_log_entries_2031_05",
                "audit_log_entries_2031_06",
                "audit_log_entries_2031_07"
            );
        (await _ActionsInAsync(_Table)).Should().Equal("may");
    }

    [Fact]
    public async Task should_keep_partition_changes_when_a_callers_transaction_scope_rolls_back()
    {
        // given - January, and the application clock then moves to May
        var clock = new FakeTimeProvider(new DateTimeOffset(2031, 1, 10, 0, 0, 0, TimeSpan.Zero));
        using var host = await _StartHostAsync(clock, monthsAhead: 0);
        clock.SetUtcNow(_Now);
        var partitions = host.Services.GetRequiredService<IAuditLogPartitions<object>>();

        // when
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await partitions.EnsureAsync(AbortToken)).Should().Be(1);
            (await partitions.DropExpiredAsync(TimeSpan.FromDays(60), AbortToken)).Should().Be(1);
        }

        // then
        (await _PartitionsAsync()).Should().Equal("audit_log_entries_2031_05");
    }

    [Fact]
    public async Task should_refuse_to_drop_a_month_inside_the_minimum_retention()
    {
        // given - the server's own clock decides, and the application clock is years ahead of it
        using var host = await _StartHostAsync(
            new FakeTimeProvider(_Now),
            monthsAhead: 0,
            minimumRetention: TimeSpan.FromDays(30)
        );
        var partitions = host.Services.GetRequiredService<IAuditLogPartitions<object>>();

        // when
        var act = () => partitions.DropExpiredAsync(TimeSpan.FromDays(1), AbortToken);

        // then
        (await act.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
        (await _PartitionsAsync()).Should().Equal("audit_log_entries_2031_05");
    }

    [Fact]
    public async Task should_still_purge_expired_rows_through_the_retention_when_partitioned_and_append_only()
    {
        // given
        var clock = new FakeTimeProvider(_Now);
        using var host = await _StartHostAsync(clock, monthsAhead: 1, appendOnly: true);
        await PostgreSqlTestDatabase.SaveAsync(host, _Now, "expired", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(host, _Now.AddDays(25), "recent", AbortToken);
        clock.SetUtcNow(_Now.AddDays(30));

        // when
        var deleted = await host
            .Services.GetRequiredService<IAuditLogRetention<object>>()
            .PurgeAsync(TimeSpan.FromDays(10), limit: 10, AbortToken);

        // then
        deleted.Should().Be(1);
        (await _ActionsInAsync(_Table)).Should().Equal("recent");
    }

    [Fact]
    public async Task should_report_the_missing_month_and_gate_readiness_when_the_current_month_has_no_partition()
    {
        // given - provisioned in May, and nothing kept the partitions since
        using (await _StartHostAsync(new FakeTimeProvider(_Now), monthsAhead: 0)) { }

        using var host = _CreateHost(new FakeTimeProvider(_Now.AddMonths(3)), monthsAhead: 0);
        var provisioner = (await _PartitionProvisionersAsync(host)).Should().ContainSingle().Subject;

        // when
        var verify = () => provisioner.VerifyAsync(AbortToken);
        var status = await provisioner.GetStatusAsync(AbortToken);

        // then
        (await verify.Should().ThrowAsync<ResourceProvisioningException>()).WithMessage(
            "*audit_log_entries_2031_08*resources provision*"
        );
        provisioner.StartupCheck.Should().Be(ResourceStartupCheck.GateReadiness);
        provisioner.CanPurge.Should().BeFalse();
        provisioner.CanDelete.Should().BeFalse();
        status
            .Should()
            .Equal(
                new KeyValuePair<string, string>("partitions", "1"),
                new KeyValuePair<string, string>("first", "audit_log_entries_2031_05"),
                new KeyValuePair<string, string>("last", "audit_log_entries_2031_05")
            );
    }

    [Fact]
    public async Task should_offer_no_partitions_resource_and_refuse_partition_calls_when_not_partitioned()
    {
        // given
        using var host = await PostgreSqlTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _Schema,
            cancellationToken: AbortToken
        );
        var partitions = host.Services.GetRequiredService<IAuditLogPartitions<object>>();

        // when
        var ensure = () => partitions.EnsureAsync(AbortToken);
        var drop = () => partitions.DropExpiredAsync(TimeSpan.FromDays(1), AbortToken);

        // then
        (await _PartitionProvisionersAsync(host)).Should().BeEmpty();
        (await _RelationKindAsync(_Table)).Should().Be('r');
        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Partitioning*");
        await drop.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Partitioning*");
    }

    private Task<IHost> _StartHostAsync(
        FakeTimeProvider clock,
        int monthsAhead,
        bool appendOnly = false,
        TimeSpan? minimumRetention = null,
        bool dropSchema = true
    )
    {
        return PostgreSqlTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _Schema,
            configureStorage: options =>
            {
                options.AppendOnly = appendOnly;
                options.Partitioning = AuditLogPartitioning.Monthly;
                options.PartitionMonthsAhead = monthsAhead;
                options.MinimumRetention = minimumRetention;
            },
            configureBuilder: builder => builder.Services.AddSingleton<TimeProvider>(clock),
            dropSchema: dropSchema,
            cancellationToken: AbortToken
        );
    }

    private IHost _CreateHost(FakeTimeProvider clock, int monthsAhead)
    {
        return PostgreSqlTestDatabase.CreateHost(
            fixture.ConnectionString,
            _Schema,
            configureStorage: options =>
            {
                options.Partitioning = AuditLogPartitioning.Monthly;
                options.PartitionMonthsAhead = monthsAhead;
            },
            configureBuilder: builder => builder.Services.AddSingleton<TimeProvider>(clock)
        );
    }

    private static async Task<List<IResourceProvisioner>> _PartitionProvisionersAsync(IHost host)
    {
        var provisioners = new List<IResourceProvisioner>();

        foreach (var source in host.Services.GetServices<IResourceProvisionerSource>())
        {
            provisioners.AddRange(
                (await source.GetProvisionersAsync(AbortToken)).Where(p =>
                    string.Equals(p.Kind, "AuditLogPartitions", StringComparison.Ordinal)
                )
            );
        }

        return provisioners;
    }

    private Task<List<string>> _PartitionsAsync()
    {
        return PostgreSqlTestDatabase.PartitionsAsync(fixture.ConnectionString, _Schema, _Table, AbortToken);
    }

    private Task<List<string>> _ActionsInAsync(string table)
    {
        return PostgreSqlTestDatabase.ActionsAsync(fixture.ConnectionString, _Schema, table, AbortToken);
    }

    private Task<char> _RelationKindAsync(string table)
    {
        return PostgreSqlTestDatabase.ScalarAsync<char>(
            fixture.ConnectionString,
            $"""SELECT relkind FROM pg_class WHERE oid = '"{_Schema}"."{table}"'::regclass;""",
            AbortToken
        );
    }
}
