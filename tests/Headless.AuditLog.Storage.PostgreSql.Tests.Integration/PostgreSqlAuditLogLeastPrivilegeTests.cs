// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

/// <summary>
/// The least-privilege deployment: the owner login provisions, and the application login, which owns nothing and has
/// no DDL rights, runs the host.
/// </summary>
[Collection<PostgreSqlAuditLogRolesFixture>]
public sealed class PostgreSqlAuditLogLeastPrivilegeTests(PostgreSqlAuditLogRolesFixture fixture) : TestBase
{
    private const string _Schema = "audit_log_pg_roles";
    private const string _Table = "audit_log_entries";
    private const string _App = PostgreSqlAuditLogRolesFixture.App;
    private static readonly DateTimeOffset _Expired = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(AuditLogPurgeAuthority.Owner, false)]
    [InlineData(AuditLogPurgeAuthority.SessionSetting, true)]
    public async Task should_gate_session_setting_deletes_by_purge_authority(
        AuditLogPurgeAuthority authority,
        bool allowed
    )
    {
        // given
        using var owner = await _ProvisionAsync(o => o.PurgeAuthority = authority);
        await PostgreSqlTestDatabase.SaveAsync(owner, _Expired, "expired", AbortToken);

        // when / then
        if (allowed)
        {
            await _ExecuteAsAppAsync(_SetPurgeSettingAndDelete);
            (await _ActionsAsync()).Should().BeEmpty();
        }
        else
        {
            var act = () => _ExecuteAsAppAsync(_SetPurgeSettingAndDelete);
            (await act.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should()
                .Be(PostgresErrorCodes.InsufficientPrivilege);
            (await _ActionsAsync()).Should().Equal("expired");
        }
    }

    [Fact]
    public async Task should_purge_through_the_owners_function_only_when_granted_execute()
    {
        // given — function is closed to PUBLIC until granted
        var clock = new FakeTimeProvider(_Now);
        using var owner = await _ProvisionAsync(o => o.PurgeAuthority = AuditLogPurgeAuthority.Owner, clock);
        await PostgreSqlTestDatabase.SaveAsync(owner, _Expired, "expired.first", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(owner, _Expired.AddMinutes(1), "expired.second", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(owner, _Now, "recent", AbortToken);
        using var app = _BuildAppHost(o => o.PurgeAuthority = AuditLogPurgeAuthority.Owner, clock);
        var retention = app.Services.GetRequiredService<IAuditLogRetention<object>>();

        // when — before EXECUTE grant, purge is refused and rows stay intact
        var withoutExecute = () => retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        (await withoutExecute.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
        (await _ActionsAsync()).Should().Equal("expired.first", "expired.second", "recent");

        // when — after EXECUTE grant, purge works oldest-first up to limit while session-setting delete stays refused
        await _GrantExecuteAsync("audit_log_entries_purge");
        var first = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 1, AbortToken);
        var second = await retention.PurgeAsync(TimeSpan.FromDays(30), limit: 10, AbortToken);
        var deleteAfterwards = () => _ExecuteAsAppAsync(_SetPurgeSettingAndDelete);

        // then
        first.Should().Be(1);
        second.Should().Be(1);
        await deleteAfterwards.Should().ThrowAsync<PostgresException>();
        (await _ActionsAsync()).Should().Equal("recent");
    }

    [Fact]
    public async Task should_refuse_a_purge_inside_the_minimum_retention_whatever_the_caller_asks()
    {
        // given — the owner function checks pg_catalog.now(), so the recent row and the app clock start from it
        static void Configure(AuditLogStorageOptions o)
        {
            o.PurgeAuthority = AuditLogPurgeAuthority.Owner;
            o.MinimumRetention = TimeSpan.FromDays(30);
        }

        var now = await PostgreSqlTestDatabase.ServerNowAsync(fixture.ConnectionString, AbortToken);
        using var owner = await _ProvisionAsync(Configure);
        await PostgreSqlTestDatabase.SaveAsync(owner, now.AddDays(-10), "ten.days.old", AbortToken);
        await PostgreSqlTestDatabase.SaveAsync(owner, _Expired, "expired", AbortToken);
        await _GrantExecuteAsync("audit_log_entries_purge");
        using var app = _BuildAppHost(Configure, new FakeTimeProvider(now));
        var retention = app.Services.GetRequiredService<IAuditLogRetention<object>>();

        // when
        var tooRecent = () => retention.PurgeAsync(TimeSpan.FromDays(1), limit: 10, AbortToken);
        var allowed = await retention.PurgeAsync(TimeSpan.FromDays(31), limit: 10, AbortToken);

        // then
        (await tooRecent.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
        allowed.Should().Be(1);
        (await _ActionsAsync()).Should().Equal("ten.days.old");
    }

    [Fact]
    public async Task should_add_the_owner_check_to_a_table_that_is_already_append_only()
    {
        // given - a release that provisioned the append-only trigger under the default authority
        using (var before = await _ProvisionAsync(_ => { }))
        {
            await PostgreSqlTestDatabase.SaveAsync(before, _Expired, "expired", AbortToken);
        }

        // when - the next release moves the purge to the owner
        using var owner = await _ProvisionAsync(
            o => o.PurgeAuthority = AuditLogPurgeAuthority.Owner,
            dropSchema: false
        );
        var act = () => _ExecuteAsAppAsync(_SetPurgeSettingAndDelete);

        // then - the recorded trigger step is unchanged, so the start passed, and the new step closed the setting
        var fault = (await act.Should().ThrowAsync<PostgresException>()).Which;
        fault.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        fault.SchemaName.Should().Be(_Schema);
        fault.TableName.Should().Be(_Table);
        (await _ActionsAsync()).Should().Equal("expired");
    }

    [Fact]
    public async Task should_create_partitions_for_a_login_without_ddl_rights_only_through_the_function()
    {
        // given
        static void Configure(AuditLogStorageOptions options)
        {
            options.Partitioning = AuditLogPartitioning.Monthly;
            options.PartitionMonthsAhead = 0;
        }

        var clock = new FakeTimeProvider(new DateTimeOffset(2031, 5, 10, 0, 0, 0, TimeSpan.Zero));
        using var owner = await _ProvisionAsync(Configure, clock);
        using var app = _BuildAppHost(Configure, clock);
        var partitions = app.Services.GetRequiredService<IAuditLogPartitions<object>>();
        clock.SetUtcNow(new DateTimeOffset(2031, 9, 1, 0, 0, 0, TimeSpan.Zero));

        // when
        var byHand = () =>
            _ExecuteAsAppAsync(
                $"""CREATE TABLE "{_Schema}"."by_hand" PARTITION OF "{_Schema}"."{_Table}" FOR VALUES FROM ('2031-09-01') TO ('2031-10-01');"""
            );
        var withoutExecute = () => partitions.EnsureAsync(AbortToken);
        await byHand.Should().ThrowAsync<PostgresException>();
        (await withoutExecute.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
        await _GrantExecuteAsync("audit_log_entries_ensure_partitions");
        var created = await partitions.EnsureAsync(AbortToken);

        // then - the partition belongs to the owner, and the application login can write to it
        created.Should().Be(1);
        (await _OwnerOfAsync("audit_log_entries_2031_09")).Should().Be(PostgreSqlAuditLogRolesFixture.Owner);
        await PostgreSqlTestDatabase.SaveAsync(app, clock.GetUtcNow(), "september", AbortToken);
        (await _ActionsAsync()).Should().Equal("september");
    }

    [Fact]
    public async Task should_drop_expired_partitions_for_a_login_granted_execute_and_guard_the_rest()
    {
        // given
        static void Configure(AuditLogStorageOptions options)
        {
            options.Partitioning = AuditLogPartitioning.Monthly;
            options.PartitionMonthsAhead = 1;
        }

        var clock = new FakeTimeProvider(new DateTimeOffset(2031, 1, 10, 0, 0, 0, TimeSpan.Zero));
        using var owner = await _ProvisionAsync(Configure, clock);
        await PostgreSqlTestDatabase.SaveAsync(owner, clock.GetUtcNow(), "january", AbortToken);
        using var app = _BuildAppHost(Configure, clock);
        var partitions = app.Services.GetRequiredService<IAuditLogPartitions<object>>();
        clock.SetUtcNow(new DateTimeOffset(2031, 2, 15, 0, 0, 0, TimeSpan.Zero));

        // when
        var withoutExecute = () => partitions.DropExpiredAsync(TimeSpan.FromDays(10), AbortToken);
        await withoutExecute.Should().ThrowAsync<PostgresException>();
        await _GrantExecuteAsync("audit_log_entries_drop_partitions");
        var dropped = await partitions.DropExpiredAsync(TimeSpan.FromDays(10), AbortToken);
        var truncate = () => _ExecuteAsAppAsync($"""TRUNCATE "{_Schema}"."audit_log_entries_2031_02";""");

        // then - the login can truncate nothing itself: it does not own the partition
        dropped.Should().Be(1);
        (await PostgreSqlTestDatabase.PartitionsAsync(fixture.ConnectionString, _Schema, _Table, AbortToken))
            .Should()
            .Equal("audit_log_entries_2031_02");
        await truncate.Should().ThrowAsync<PostgresException>();
    }

    private const string _SetPurgeSettingAndDelete = $"""
        BEGIN;
        SELECT pg_catalog.set_config('headless.audit_log_purge', 'on', true);
        DELETE FROM "{_Schema}"."{_Table}";
        COMMIT;
        """;

    /// <summary>
    /// Provisions as the owner login with an append-only table, then grants the application login what a deployment
    /// grants it: the schema, and reading, writing, and deleting rows. Deleting is granted so that only the trigger
    /// stands between that login and the rows.
    /// </summary>
    private async Task<IHost> _ProvisionAsync(
        Action<AuditLogStorageOptions> configure,
        TimeProvider? clock = null,
        bool dropSchema = true
    )
    {
        if (dropSchema)
        {
            await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, _Schema, AbortToken);
        }

        var host = await PostgreSqlTestDatabase.StartHostAsync(
            fixture.OwnerConnectionString,
            _Schema,
            configureStorage: options =>
            {
                options.AppendOnly = true;
                configure(options);
            },
            configureBuilder: clock is null ? null : builder => builder.Services.AddSingleton(clock),
            dropSchema: false,
            cancellationToken: AbortToken
        );

        try
        {
            await PostgreSqlTestDatabase.ExecuteAsync(
                fixture.OwnerConnectionString,
                $"""
                GRANT USAGE ON SCHEMA "{_Schema}" TO "{_App}";
                GRANT SELECT, INSERT, DELETE ON "{_Schema}"."{_Table}" TO "{_App}";
                """,
                AbortToken
            );

            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    /// <summary>Builds, without starting, the host the application login runs: it provisions nothing.</summary>
    private IHost _BuildAppHost(Action<AuditLogStorageOptions> configure, TimeProvider? clock = null)
    {
        return PostgreSqlTestDatabase.CreateHost(
            fixture.AppConnectionString,
            _Schema,
            configureStorage: options =>
            {
                options.AppendOnly = true;
                configure(options);
            },
            configureBuilder: clock is null ? null : builder => builder.Services.AddSingleton(clock),
            setupResources: false
        );
    }

    private Task _GrantExecuteAsync(string function)
    {
        return PostgreSqlTestDatabase.ExecuteAsync(
            fixture.OwnerConnectionString,
            $"""GRANT EXECUTE ON FUNCTION "{_Schema}"."{function}" TO "{_App}";""",
            AbortToken
        );
    }

    private Task _ExecuteAsAppAsync(string sql)
    {
        return PostgreSqlTestDatabase.ExecuteAsync(fixture.AppConnectionString, sql, AbortToken);
    }

    private Task<List<string>> _ActionsAsync()
    {
        return PostgreSqlTestDatabase.ActionsAsync(fixture.ConnectionString, _Schema, _Table, AbortToken);
    }

    private Task<string> _OwnerOfAsync(string table)
    {
        return PostgreSqlTestDatabase.ScalarAsync<string>(
            fixture.ConnectionString,
            $"""SELECT pg_get_userbyid(relowner)::text FROM pg_class WHERE oid = '"{_Schema}"."{table}"'::regclass;""",
            AbortToken
        );
    }
}
