// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogFailureModesTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    [Fact]
    public async Task should_fail_the_start_with_the_driver_error_when_database_unreachable()
    {
        // given — port 1 is reserved and won't accept connections; short timeout to fail fast.
        const string unreachable =
            "Host=127.0.0.1;Port=1;Database=missing;Username=postgres;Password=placeholder-never-used;Timeout=2";

        // when / then
        await _AssertStartFailsAsync<NpgsqlException>(unreachable);
    }

    [Fact]
    public async Task should_fail_the_start_with_the_driver_error_when_authentication_fails()
    {
        // given — point at the real fixture with a wrong password
        var badAuth = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Password = "wrong-password",
        }.ToString();

        // when / then
        await _AssertStartFailsAsync<PostgresException>(badAuth);
    }

    [Fact]
    public async Task should_succeed_when_multiple_hosts_initialize_concurrently_against_same_schema()
    {
        // given — 5 hosts racing to create the same schema/table via idempotent DDL
        const string schema = "audit_log_pg_concurrent";
        await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, schema, AbortToken);
        var hosts = Enumerable
            .Range(0, 5)
            .Select(_ => PostgreSqlTestDatabase.CreateHost(fixture.ConnectionString, schema))
            .ToArray();

        try
        {
            // when
            await Task.WhenAll(hosts.Select(h => h.StartAsync(AbortToken)));

            // then — exactly one table and the full 6-index complement exist
            (await _CountTablesAsync(schema, "audit_log_entries"))
                .Should()
                .Be(1);
            (await _CountIndexesAsync(schema, "audit_log_entries")).Should().Be(6);
        }
        finally
        {
            foreach (var host in hosts)
            {
                host.Dispose();
            }
        }
    }

    [Fact]
    public async Task should_create_a_full_index_set_for_each_table_sharing_a_schema()
    {
        // given — PostgreSQL index names are unique per schema, so two tables share a schema only when derived from table name
        const string schema = "audit_log_pg_two_tables";
        await PostgreSqlTestDatabase.DropSchemaAsync(fixture.ConnectionString, schema, AbortToken);
        using var primary = PostgreSqlTestDatabase.CreateHost(fixture.ConnectionString, schema);
        using var archive = PostgreSqlTestDatabase.CreateHost(
            fixture.ConnectionString,
            schema,
            configureStorage: options => options.TableName = "audit_log_archive"
        );

        // when
        await primary.StartAsync(AbortToken);
        await archive.StartAsync(AbortToken);

        // then
        (await _CountTablesAsync(schema, "audit_log_entries"))
            .Should()
            .Be(1);
        (await _CountTablesAsync(schema, "audit_log_archive")).Should().Be(1);
        (await _CountIndexesAsync(schema, "audit_log_entries")).Should().Be(6);
        (await _CountIndexesAsync(schema, "audit_log_archive")).Should().Be(6);
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(41, false)]
    public void should_validate_table_name_against_derived_index_identifier_limit(int length, bool valid)
    {
        // given — "ix_<table>_tenant_account_time" is the longest derived name: 40 chars = 63 bytes, 41 chars = 64 bytes
        using var host = PostgreSqlTestDatabase.CreateHost(
            fixture.ConnectionString,
            "audit_log_pg_failure",
            configureStorage: options => options.TableName = new string('a', length)
        );
        var options = host.Services.GetRequiredService<IOptions<AuditLogStorageOptions>>();

        // when / then
        if (valid)
        {
            options.Value.TableName.Should().HaveLength(length);
        }
        else
        {
            options
                .Invoking(x => x.Value)
                .Should()
                .Throw<OptionsValidationException>()
                .Which.Failures.Should()
                .Contain(failure => failure.Contains("63", StringComparison.Ordinal));
        }
    }

    private static async Task _AssertStartFailsAsync<TDriverException>(string connectionString)
        where TDriverException : Exception
    {
        using var host = PostgreSqlTestDatabase.CreateHost(
            connectionString,
            "audit_log_pg_failure",
            setupResources: false
        );

        (
            await FluentActions
                .Awaiting(() => host.StartAsync(AbortToken))
                .Should()
                .ThrowAsync<ResourceProvisioningException>()
        )
            .WithInnerException<SchemaRunnerException>()
            .WithInnerException<TDriverException>();
    }

    private async Task<int> _CountTablesAsync(string schema, string table)
    {
        var count = await PostgreSqlTestDatabase.ScalarAsync<long>(
            fixture.ConnectionString,
            """
            SELECT COUNT(*)
            FROM information_schema.tables
            WHERE table_schema = @schema AND table_name = @table
            """,
            [(nameof(schema), schema), (nameof(table), table)],
            AbortToken
        );

        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }

    private async Task<int> _CountIndexesAsync(string schema, string table)
    {
        // Matches the 6 `CREATE INDEX IF NOT EXISTS ix_<table>_*` statements; excludes PK index (`pk_<table>`).
        var count = await PostgreSqlTestDatabase.ScalarAsync<long>(
            fixture.ConnectionString,
            """
            SELECT COUNT(*)
            FROM pg_indexes
            WHERE schemaname = @schema AND tablename = @table AND indexname LIKE 'ix_' || @table || '_%'
            """,
            [(nameof(schema), schema), (nameof(table), table)],
            AbortToken
        );

        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }
}
